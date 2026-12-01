using CommunityToolkit.Diagnostics;
using DoricoNet.Attributes;
using DoricoNet.Exceptions;
using DoricoNet.Json;
using DoricoNet.Requests;
using DoricoNet.Responses;
using Lea;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DoricoNet.Comms;

/// <summary>
/// Abstraction for communicating with Dorico.
/// 
/// Dorico communicates via a WebSocket, when Dorico.Net sends a request, Dorico sends a response. These messages are
/// in JSON format.
/// 
/// Dorico's responses return in the same order as it received the requests. If multiple requests are sent in quick
/// succession, the responses will be in the same order.  When calling SendAsync(), the method waits for its response
/// before returning.
/// 
/// Dorico also sends some messages without being tromped by a request.  StatusResponse and SelectionChanged are good
/// examples. When this happens, The responses are published via an event aggregator (Lea). 
/// </summary>
/// <remarks>
/// Constructor
/// </remarks>
/// <param name="doricoWebSocket">Dorico specific WebSocket object</param>
/// <param name="eventAggregator">Event aggregator instance</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "_sendLock's AvailableWaitHandle is never used, so it holds nothing that needs disposing.")]
public partial class DoricoCommsContext(
    IClientWebSocketWrapper socket,
    IEventAggregator eventAggregator,
    ILogger logger) : IDoricoCommsContext
{
    private static readonly object statusLock = new();
    private readonly ConcurrentQueue<RequestInfo> _responseQueue = new();

    // Held while a request (and its marker) is queued and sent, so the queue order matches the order the
    // messages go out, and so there is never more than one socket send in progress.
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    // Held by the receive thread while it matches a response to the queue, and by the handshake while it clears
    // the queue.
    private readonly Lock _queueLock = new();
    private readonly Dictionary<string, Type> _responseTypeMap = BuildResponseTypeMap();
	private readonly JsonSerializerOptions _jsonSerializationOptions = CreateJsonOptions();
	private static JsonSerializerOptions CreateJsonOptions()
	{
		var o = new JsonSerializerOptions
		{
			PropertyNameCaseInsensitive = true,
			NumberHandling = JsonNumberHandling.AllowReadingFromString
		};

		// This makes ALL enums tolerant (WindowMode, ToolType, NoteInputMode, etc.)
		o.Converters.Add(new SafeEnumJsonConverterFactory());

		return o;
	}
	private string _lastStatusContent = JsonSerializer.Serialize(StatusResponse.Create());

    #region LoggerMessages

    [LoggerMessage(LogLevel.Information, "Connection opened")]
    partial void LogConnectionOpened();

    [LoggerMessage(LogLevel.Information, "Connection closed: status description: {CloseStatusDescription}")]
    partial void LogConnectionClosed(string? closeStatusDescription);

    [LoggerMessage(LogLevel.Debug, "Message received: {Message}\n{Content}")]
    partial void LogMessageReceived(string message, string content);

    [LoggerMessage(LogLevel.Debug, "sent Request: {RequestType}\n{Content}")]
    partial void LogMessageSent(Type requestType, string content);

    [LoggerMessage(LogLevel.Error, "unknown response received:\n{Content}")]
    partial void LogUnknownResponseError(string content);

    [LoggerMessage(LogLevel.Information, "Request '{RequestType}' canceled.")]
    partial void LogRequestCanceled(string requestType);

    [LoggerMessage(LogLevel.Information, "Request '{RequestType}' timed out.")]
    partial void LogRequestTimedOut(string requestType);

    [LoggerMessage(LogLevel.Error, "Request '{RequestType}' could not be sent.")]
    partial void LogRequestSendFailed(Exception exception, string requestType);

    #endregion

    /// <inheritdoc/>
    public WebSocketState State => socket.State;

    /// <inheritdoc/>
    public Collection<string> HideMessageTypes { get; } = [];

    /// <inheritdoc/>
    public bool Echo { get; set; } = true;

    /// <inheritdoc/>
    public bool IsRunning { get; private set; }

    private StatusResponse? _currentStatus;
    /// <inheritdoc/>
    public StatusResponse? CurrentStatus
    {
        get
        {
            lock (statusLock)
            {
                return _currentStatus;
            }
        }
        private set
        {
            lock (statusLock)
            {
                _currentStatus = value;
            }
        }
    }

    /// <inheritdoc/>
    public async Task ConnectAsync(IConnectionArguments connectionArgs)
    {
        Guard.IsNotNull(connectionArgs, nameof(connectionArgs));

        if (State == WebSocketState.Open)
        {
            throw new DoricoConnectedException();
        }

        _responseQueue.Clear();

        await socket.ConnectAsync(new Uri(connectionArgs.Address),
            connectionArgs.CancellationToken ?? CancellationToken.None).ConfigureAwait(false);
        LogConnectionOpened();

        Start();
    }

    /// <inheritdoc/>
    public void Start()
    {
        if (State == WebSocketState.Open && !IsRunning)
        {
            IsRunning = true;

            _ = Task.Factory.StartNew(async () =>
            {
                var responseBytes = new byte[1024];
                var responseBuffer = new ArraySegment<byte>(responseBytes);

                while (IsRunning)
                {
                    var responseInfo = await GetNextResponse(responseBuffer).ConfigureAwait(false);
                    var isDisconnected = await IsDisconnected(responseInfo.Response).ConfigureAwait(false);

                    if (!isDisconnected && responseInfo.Content.Length > 0)
                    {
                        HandleWebsocketResponse(responseInfo.Content);
                    }
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    private async Task<bool> IsDisconnected(WebSocketReceiveResult response)
    {
        var result = false;

        if (response.MessageType == WebSocketMessageType.Close)
        {
            LogConnectionClosed(response.CloseStatusDescription);
            IsRunning = false;

            // clear out request queue
            while (_responseQueue.TryDequeue(out var item))
            {
                if (!item.IsAborted)
                {
                    Signal(item);
                }
            }

            // Close response has no body so can't be processed by HandleWebsocketResponse.
            await eventAggregator.PublishAsync(new DisconnectResponse(response)).ConfigureAwait(false);

            result = true;
        }

        return result;
    }

    /// <inheritdoc/>
    public async Task StopAsync(CancellationToken cancellationToken, int timeout = -1)
    {
        socket.AssertSocketOpen();

        var request = new DisconnectRequest();
        await SendAsync(request, cancellationToken, timeout).ConfigureAwait(false);

        if (request.IsAborted)
        {
            throw new DoricoException("Request was canceled or timed out.");
        }
    }

    /// <inheritdoc/>
    public async Task<IDoricoResponse?> SendAsync(
        IDoricoRequest request,
        CancellationToken cancellationToken,
        int timeout = 30000)
    {
        Guard.IsNotNull(request, nameof(request));
        socket.AssertSocketOpen();

        var resetEvent = new ManualResetEvent(false);
        var requestInfo = new RequestInfo(request, resetEvent);

        // The timeout covers the whole call: waiting for another request's send, this request's send, and the
        // wait for the response.
        var stopwatch = Stopwatch.StartNew();
        TimeSpan Remaining() => timeout < 0
            ? Timeout.InfiniteTimeSpan
            : TimeSpan.FromMilliseconds(Math.Max(0, timeout - stopwatch.ElapsedMilliseconds));

        try
        {
            if (!await _sendLock.WaitAsync(Remaining(), cancellationToken).ConfigureAwait(false))
            {
                throw new TimeoutException();
            }

            // The lock is held until the send finishes, even if this caller stops waiting for it first, because a
            // second send can't start while one is in progress.
            var send = SendLockedAsync(request, requestInfo);
            _ = send.ContinueWith(
                t =>
                {
                    _ = t.Exception; // Observed here in case the caller has stopped waiting.
                    _sendLock.Release();
                },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            await send.WaitAsync(Remaining(), cancellationToken).ConfigureAwait(false);

            var waitResult = WaitHandle.WaitAny([resetEvent, cancellationToken.WaitHandle], Remaining());

            switch (waitResult)
            {
                case WaitHandle.WaitTimeout:
                    requestInfo.IsTimedOut = true;
                    ((DoricoRequestBase)request).Abort();
                    LogRequestTimedOut(request.GetType().Name);
                    break;
                case 1:
                    requestInfo.IsCanceled = true;
                    ((DoricoRequestBase)request).Abort();
                    LogRequestCanceled(request.GetType().Name);
                    break;
                default:
                    break;
            }
        }
        catch (TimeoutException)
        {
            // Timed out before the request was sent, or while it was being sent.
            requestInfo.IsTimedOut = true;
            ((DoricoRequestBase)request).Abort();
            LogRequestTimedOut(request.GetType().Name);
        }
        catch (OperationCanceledException)
        {
            requestInfo.IsCanceled = true;
            ((DoricoRequestBase)request).Abort();
            LogRequestCanceled(request.GetType().Name);
        }
        catch (Exception ex)
        {
            // The send (of the request or its marker) failed. Don't let this entry take a later request's
            // response.
            requestInfo.IsCanceled = true;
            ((DoricoRequestBase)request).Abort();
            LogRequestSendFailed(ex, request.GetType().Name);
        }
        finally
        {
            resetEvent.Dispose();
        }

        return request.Response ?? request.ErrorResponse;
    }

    private async Task SendLockedAsync(IDoricoRequest request, RequestInfo requestInfo)
    {
        await SendMarkerIfNeededAsync(request).ConfigureAwait(false);

        // The caller gave up while the marker was being sent. Don't send the request: the caller has been told
        // it was abandoned, and a command must not then run anyway.
        if (requestInfo.IsCanceled || requestInfo.IsTimedOut)
        {
            return;
        }

        _responseQueue.Enqueue(requestInfo);

        // Not the caller's token: cancelling a send part way through breaks the WebSocket. The caller's token
        // still cancels the wait for the send and for the response.
        await socket.SendAsync(Encoding.UTF8.GetBytes(request.Message), WebSocketMessageType.Text, true,
            CancellationToken.None).ConfigureAwait(false);

        // Logged under the lock, so the log shows messages in the order they were sent.
        LogSent(request);
    }

    private void LogSent(IDoricoRequest request)
    {
        if (Echo && !HideMessageTypes.Contains(request.MessageId))
        {
            LogMessageSent(request.GetType(), request.Message);
        }
    }

    // Responses carry no request ID, so after a request is abandoned there is no telling whether the next
    // response of its type is a late answer to it or the answer to a newer request. A marker request with a
    // different response type, sent in between, settles it: once the marker is answered, everything sent
    // before it has either been answered or never will be.
    private async Task SendMarkerIfNeededAsync(IDoricoRequest next)
    {
        // A disconnect empties the queue anyway.
        if (next is DisconnectRequest)
        {
            return;
        }

        // Markers aren't sent during the handshake. The handshake runs one request at a time, so anything still
        // queued is abandoned: drop it rather than let it take the next handshake response. The cost is that a
        // late answer to an abandoned handshake request is taken as the answer to the new one.
        if (next is ConnectRequest or ConnectWithSessionRequest or AcceptSessionTokenRequest)
        {
            // Entries only ever become abandoned, and new ones are only added under _sendLock (held here), so
            // this can't clear one that something is waiting for. _queueLock stops the receive thread, which
            // peeks and then dequeues, from dequeuing the new handshake entry in place of a cleared one.
            lock (_queueLock)
            {
                if (_responseQueue.All(x => x.IsAborted))
                {
                    _responseQueue.Clear();
                }
            }

            return;
        }

        // A marker is needed if an abandoned entry isn't already followed by one. A marker that was sent
        // normally clears itself; one whose send failed is never answered, so it is as unsettled as an
        // abandoned request.
        var needsMarker = false;

        foreach (var entry in _responseQueue)
        {
            if (entry.IsCanceled || entry.IsTimedOut)
            {
                needsMarker = true;
            }
            else if (entry.IsMarker)
            {
                needsMarker = false;
            }
        }

        if (!needsMarker)
        {
            return;
        }

        // The marker's response type must differ from every abandoned entry's: otherwise one that is never
        // answered would take the marker's answer and leave the marker in the queue, where it could stop an
        // unprompted-type answer (status) reaching the request behind it. Both types being taken at once is
        // unlikely; then settle for one that differs from the next request.
        var taken = _responseQueue.Where(x => x.IsCanceled || x.IsTimedOut).Select(x => x.Request.ResponseType)
            .Append(next.ResponseType)
            .ToHashSet();

        DoricoRequestBase marker =
            !taken.Contains(typeof(VersionResponse)) ? new GetAppInfoRequest()
            : !taken.Contains(typeof(CommandListResponse)) ? new GetCommandsRequest()
            : next.ResponseType == typeof(VersionResponse) ? new GetCommandsRequest()
            : new GetAppInfoRequest();

        // Nothing waits for the marker's response.
        var markerInfo = new RequestInfo(marker, null) { IsMarker = true };
        _responseQueue.Enqueue(markerInfo);

        try
        {
            // Not the caller's token: cancelling a send part way through breaks the WebSocket.
            await socket.SendAsync(Encoding.UTF8.GetBytes(marker.Message), WebSocketMessageType.Text, true,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            markerInfo.IsCanceled = true;
            throw;
        }

        LogSent(marker);
    }

    private void ResponseHandler(IEvent evt)
    {
        var response = (DoricoResponseBase)evt;

        // Peeking and then dequeuing must not be split by the handshake clearing the queue.
        lock (_queueLock)
        {
            if (response is not DoricoUnpromptedResponseBase)
            {
                // Dorico answers in the order it receives requests, so an abandoned request which this response
                // can't be answering is never going to be answered.
                while (_responseQueue.TryPeek(out var skipped) && skipped.IsAborted && !Answers(response, skipped))
                {
                    _responseQueue.TryDequeue(out _);
                }
            }

            if (_responseQueue.TryPeek(out var requestInfo) && Answers(response, requestInfo))
            {
                if (!requestInfo.IsAborted)
                {
                    _responseQueue.TryDequeue(out _);

                    if (response is Response { Code: "kError" } errorResponse)
                    {
                        ((DoricoRequestBase)requestInfo.Request).SetErrorResponse(errorResponse);
                    }
                    else
                    {
                        ((DoricoRequestBase)requestInfo.Request).SetResponse(response);
                    }

                    Signal(requestInfo);
                }
                else if (response is not DoricoUnpromptedResponseBase)
                {
                    // A late answer to an abandoned request: discard it. An unprompted message can't be told
                    // apart from a late answer, so those are left for the marker to settle.
                    //
                    // Known limitation: markers only protect requests sent after the abandonment. A request
                    // already queued behind one that is never answered loses its answer here when it expects
                    // the same response type (every command expects Response) or its answer is kError, and
                    // then times out. Without request IDs in Dorico's responses this can't be told apart from
                    // the far more common case of a late answer; the next request's marker recovers.
                    _responseQueue.TryDequeue(out _);
                }
            }
        }

        if (response is DoricoUnpromptedResponseBase)
        {
            if (response is StatusResponse status)
            {
                CurrentStatus = status;
            }

            eventAggregator.Publish(evt);
        }
    }

    // The sender disposes the event as soon as it stops waiting, which can happen (on a timeout or cancel) after
    // the receive thread has checked IsAborted. Letting that throw would end the receive loop.
    private static void Signal(RequestInfo requestInfo)
    {
        try
        {
            requestInfo.ResetEvent?.Set();
        }
        catch (ObjectDisposedException)
        {
            // Nothing is waiting any more.
        }
    }

    // A marker is only answered by its own response type, never by kError: getappinfo and getcommands aren't
    // expected to fail once connected, and a marker left in the queue (when an abandoned request of the same type
    // took its answer) mustn't take the next request's kError.
    private static bool Answers(DoricoResponseBase response, RequestInfo requestInfo)
        => requestInfo.Request.ResponseType == response.GetType()
            || (response is Response { Code: "kError" } && !requestInfo.IsMarker);

    private async Task<(WebSocketReceiveResult Response, string Content)> GetNextResponse(
        ArraySegment<byte> responseBuffer)
    {
        WebSocketReceiveResult response;
        StringBuilder sb = new();

        do
        {
            response = await socket.ReceiveAsync(responseBuffer, CancellationToken.None).ConfigureAwait(false);

            if (response.Count == 0)
            {
                continue;
            }

            var messageBytes = responseBuffer.Skip(responseBuffer.Offset).Take(response.Count).ToArray();
            sb.Append(Encoding.UTF8.GetString(messageBytes));
        }
        while (!response.EndOfMessage);

        return (response, sb.ToString());
    }

    private void HandleWebsocketResponse(string content)
    {
        var jObj = JsonNode.Parse(content);
        var message = jObj!["message"]?.ToString();

        if (message == null || !_responseTypeMap.TryGetValue(message, out var responseType))
        {
            LogUnknownResponseError(content);
            return;
        }

        DoricoResponseBase? responseObj = null;

        if (content.Contains("\"message\": \"status\"", StringComparison.Ordinal))
        {
            if (!_responseQueue.TryPeek(out var requestInfo) || requestInfo.IsAborted ||
                requestInfo.Request.ResponseType != typeof(StatusResponse))
            {
                // non requested status response are likely to be partial payloads.
                // Apply these as a patch to the current status.

                _lastStatusContent = JsonUtils.Merge(_lastStatusContent, content, true);
                try
                {               
                    responseObj = JsonSerializer.Deserialize<StatusResponse>(_lastStatusContent,
                        _jsonSerializationOptions);
                }
                catch 
                {
					// Handle deserialization errors
					LogUnknownResponseError(content);
				}
            }
            else
            {
                _lastStatusContent = content;
            }
        }

        try
        {        
            responseObj ??= (DoricoResponseBase?)JsonSerializer.Deserialize(
                content,
                responseType,
                _jsonSerializationOptions);
		}
		catch
		{
			// Handle deserialization errors
			LogUnknownResponseError(content);
		}

		if (responseObj != null)
        {
            responseObj.RawJson = content;

            if (Echo && !HideMessageTypes.Contains(message!))
            {
                LogMessageReceived(message, content);
            }

            ResponseHandler(responseObj);
        }
    }

    private static Dictionary<string, Type> BuildResponseTypeMap()
    {
        var map = new Dictionary<string, Type>();
        var responseTypes = Assembly.GetExecutingAssembly().GetTypes()
            .Where(x => typeof(DoricoResponseBase).IsAssignableFrom(x));

        foreach (var type in responseTypes)
        {
            string messageId = ((ResponseMessageAttribute)type
                .GetCustomAttributes(typeof(ResponseMessageAttribute), true).Single()).MessageId;

            if (messageId != null)
            {
                map[messageId] = type;
            }
        }

        return map;
    }

    private record RequestInfo(IDoricoRequest Request, ManualResetEvent? ResetEvent)
    {
        // Set by the sending thread and read by the receive thread.
        private volatile bool _isCanceled;
        private volatile bool _isTimedOut;

        public bool IsCanceled { get => _isCanceled; set => _isCanceled = value; }

        public bool IsTimedOut { get => _isTimedOut; set => _isTimedOut = value; }

        public bool IsMarker { get; init; }

        public bool IsAborted => IsCanceled || IsTimedOut || IsMarker;
    }
}
