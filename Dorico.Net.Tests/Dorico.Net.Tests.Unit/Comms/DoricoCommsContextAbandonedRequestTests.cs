using DoricoNet.Comms;
using DoricoNet.Requests;
using DoricoNet.Responses;
using Lea;
using Microsoft.Extensions.Logging;
using Moq;
using System.Diagnostics.CodeAnalysis;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

namespace Dorico.Net.Tests.Unit.Comms;

/// <summary>
/// What happens to later requests after one has been cancelled or has timed out.
/// </summary>
[ExcludeFromCodeCoverage]
[TestFixture]
public class DoricoCommsContextAbandonedRequestTests
{
    private const string AppInfo = """{"message":"version","variant":"Pro","number":"5"}""";
    private const string CommandList = """{"message":"commandlist","commands":[]}""";
    private const string Error = """{"message":"response","code":"kError","detail":"kNotAllowed"}""";
    private const string Connected = """{"message":"response","code":"kConnected"}""";

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private FakeSocket _socket = null!;
    private Mock<ILogger> _logger = null!;
    private DoricoCommsContext _context = null!;

    [SetUp]
    public void SetUp()
    {
        _socket = new FakeSocket();
        _logger = new Mock<ILogger>();
        _logger.Setup(x => x.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        _context = new DoricoCommsContext(_socket, Mock.Of<IEventAggregator>(), _logger.Object);
        _context.Start();
    }

    [TearDown]
    public void TearDown() => _socket.Close();

    [TestCase(true)]
    [TestCase(false)]
    public async Task LateResponse_IsNotGivenToTheNextRequest(bool cancel)
    {
        await Abandon(new GetFlowsRequest(), cancel);

        var next = Send(new GetFlowsRequest());
        await ExpectSent("getappinfo", "getflows");
        _socket.Deliver(Flows(1), AppInfo, Flows(2));

        Assert.That(await ScoreIdOf(next), Is.EqualTo(2));
    }

    [Test]
    public async Task ResponseThatNeverArrives_DoesNotAffectLaterRequests()
    {
        await Abandon(new GetFlowsRequest());

        var next = Send(new GetFlowsRequest());
        await ExpectSent("getappinfo", "getflows");
        _socket.Deliver(AppInfo, Flows(2));

        Assert.That(await ScoreIdOf(next), Is.EqualTo(2));

        // Everything is accounted for, so no further marker request is needed.
        var later = Send(new GetFlowsRequest());
        await ExpectSent("getflows");
        _socket.Deliver(Flows(3));

        Assert.That(await ScoreIdOf(later), Is.EqualTo(3));
    }

    [Test]
    public async Task AppInfoNeverAnswered_UsesADifferentMarkerRequest()
    {
        await Abandon(new GetAppInfoRequest());

        var next = Send(new GetAppInfoRequest());
        await ExpectSent("getcommands", "getappinfo");
        _socket.Deliver(CommandList, AppInfo);

        Assert.That(await next.WaitAsync(Wait), Is.TypeOf<VersionResponse>());
    }

    [Test]
    public async Task SeveralAbandonedRequests_ArePartlyAnswered()
    {
        await Abandon(new GetFlowsRequest());
        var second = Send(new GetFlowsRequest(), timeout: 100);
        await ExpectSent("getappinfo", "getflows");
        await second.WaitAsync(Wait);

        var third = Send(new GetFlowsRequest());
        await ExpectSent("getappinfo", "getflows");
        // The first request is never answered; everything after it is, in order.
        _socket.Deliver(AppInfo, Flows(2), AppInfo, Flows(3));

        Assert.That(await ScoreIdOf(third), Is.EqualTo(3));
    }

    [Test]
    public async Task LateError_IsNotGivenToTheNextRequest()
    {
        await Abandon(new GetFlowsRequest());

        var next = Send(new GetFlowsRequest());
        await ExpectSent("getappinfo", "getflows");
        _socket.Deliver(Error, AppInfo, Flows(2));

        Assert.That(await ScoreIdOf(next), Is.EqualTo(2));
    }

    [Test]
    public async Task RequestThatFailedToSend_DoesNotAffectTheNextOne()
    {
        _socket.FailNextSend = true;
        await Send(new GetFlowsRequest()).WaitAsync(Wait);

        var next = Send(new GetFlowsRequest());
        await ExpectSent("getappinfo", "getflows");
        _socket.Deliver(AppInfo, Flows(2));

        Assert.That(await ScoreIdOf(next), Is.EqualTo(2));
    }

    [Test]
    public async Task MarkerThatFailedToSend_DoesNotTakeALaterResponse()
    {
        await Abandon(new GetFlowsRequest());

        // The marker (getappinfo) fails to send, so it is left in the queue and is never answered.
        _socket.FailNextSend = true;
        var failed = new GetFlowsRequest();
        await Send(failed).WaitAsync(Wait);
        Assert.That(failed.IsAborted, Is.True);

        // The abandoned request's late answer arrives, leaving only the failed marker in the queue. The status
        // message after it shows when both have been handled.
        _socket.Deliver(Flows(1), """{"message": "status", "hasScore": true}""");
        Assert.That(SpinWait.SpinUntil(() => _context.CurrentStatus?.HasScore == true, Wait), Is.True);

        // A request with the same response type as the failed marker still needs a marker of its own.
        var next = Send(new GetAppInfoRequest());
        await ExpectSent("getcommands", "getappinfo");
        _socket.Deliver(CommandList, AppInfo);

        Assert.That(await next.WaitAsync(Wait), Is.TypeOf<VersionResponse>());
    }

    [Test]
    public async Task ConcurrentRequests_AreSentOneAtATime()
    {
        await Abandon(new GetFlowsRequest());

        // Hold the first request's marker part way through its send.
        _socket.HoldNextSend = true;
        var first = Send(new GetFlowsRequest());
        await ExpectSent("getappinfo");

        // Give the second request time to try to send while the first is still sending.
        var second = Send(new GetFlowsRequest());
        await Task.Delay(200);
        _socket.ReleaseSend();

        // The first request's marker covers the second too.
        await ExpectSent("getflows", "getflows");
        _socket.Deliver(AppInfo, Flows(2), Flows(3));

        Assert.Multiple(async () =>
        {
            Assert.That(await ScoreIdOf(first), Is.EqualTo(2));
            Assert.That(await ScoreIdOf(second), Is.EqualTo(3));
        });
    }

    [Test]
    public async Task HandshakeRequest_IsNotBlockedByOneThatFailedToSend()
    {
        _socket.FailNextSend = true;
        var failed = new ConnectWithSessionRequest("test", "token");
        await Send(failed).WaitAsync(Wait);
        Assert.That(failed.IsAborted, Is.True);

        var next = Send(new ConnectWithSessionRequest("test", "token"));
        await ExpectSent("connect");
        _socket.Deliver(Connected);

        Assert.That(((Response?)await next.WaitAsync(Wait))?.Code, Is.EqualTo("kConnected"));
    }

    [Test]
    public async Task ErrorAfterAMarkerLostItsAnswer_IsGivenToTheRequest()
    {
        // The abandoned getappinfo is never answered. The next request is getcommands, so neither marker type
        // is free and getappinfo is used: the abandoned request takes its answer and the marker is left in the
        // queue.
        await Abandon(new GetAppInfoRequest());

        var next = Send(new GetCommandsRequest());
        await ExpectSent("getappinfo", "getcommands");
        _socket.Deliver(AppInfo, Error);

        Assert.That(((Response?)await next.WaitAsync(Wait))?.Code, Is.EqualTo("kError"));
    }

    [Test]
    public async Task CancelDuringSend_DoesNotBreakTheSocket()
    {
        using var cancellation = new CancellationTokenSource();
        _socket.HoldNextSend = true;
        var cancelled = new GetFlowsRequest();
        var response = Send(cancelled, cancellation.Token);
        await ExpectSent("getflows");

        await cancellation.CancelAsync();
        _socket.ReleaseSend();
        await response.WaitAsync(Wait);

        Assert.Multiple(() =>
        {
            Assert.That(cancelled.IsAborted, Is.True);
            Assert.That(_context.State, Is.EqualTo(WebSocketState.Open));
        });

        var next = Send(new GetFlowsRequest());
        await ExpectSent("getappinfo", "getflows");
        _socket.Deliver(Flows(1), AppInfo, Flows(2));

        Assert.That(await ScoreIdOf(next), Is.EqualTo(2));
    }

    [TestCase(true, "Request 'GetFlowsRequest' canceled.")]
    [TestCase(false, "Request 'GetFlowsRequest' timed out.")]
    public async Task AbandonedRequest_IsLoggedByItsType(bool cancel, string expected)
    {
        await Abandon(new GetFlowsRequest(), cancel);

        VerifyLogged(LogLevel.Information, expected);
    }

    [Test]
    public async Task FailedSend_IsLogged()
    {
        _socket.FailNextSend = true;
        await Send(new GetFlowsRequest()).WaitAsync(Wait);

        VerifyLogged(LogLevel.Error, "Request 'GetFlowsRequest' could not be sent.", typeof(WebSocketException));
    }

    [Test]
    public async Task StuckSend_DoesNotHoldUpRequestsPastTheirTimeout()
    {
        _socket.HoldNextSend = true;
        var stuck = new GetFlowsRequest();
        var first = Send(stuck, timeout: 300);
        await ExpectSent("getflows");

        var waiting = new GetFlowsRequest();
        var second = Send(waiting, timeout: 300);

        await Task.WhenAll(first, second).WaitAsync(Wait);

        Assert.Multiple(() =>
        {
            Assert.That(stuck.IsAborted, Is.True);
            Assert.That(waiting.IsAborted, Is.True);
        });

        _socket.ReleaseSend();
    }

    [Test]
    public async Task RequestAbandonedDuringItsMarkerSend_IsNotSent()
    {
        await Abandon(new GetFlowsRequest());

        // Hold the marker's send until the request has timed out.
        _socket.HoldNextSend = true;
        var abandoned = new GetFlowsRequest();
        var response = Send(abandoned, timeout: 300);
        await ExpectSent("getappinfo");
        await response.WaitAsync(Wait);
        Assert.That(abandoned.IsAborted, Is.True);
        _socket.ReleaseSend();

        // The next message sent is the next request's, and the queued marker covers it.
        var next = Send(new GetFlowsRequest());
        await ExpectSent("getflows");
        _socket.Deliver(AppInfo, Flows(2));

        Assert.Multiple(async () =>
        {
            Assert.That(await ScoreIdOf(next), Is.EqualTo(2));
            Assert.That(_socket.HasUnreadSent, Is.False);
        });
    }

    [Test]
    public async Task MarkerType_DiffersFromEveryAbandonedRequest()
    {
        // getappinfo is never answered, so a getappinfo marker would lose its answer to it.
        _socket.FailNextSend = true;
        await Send(new GetAppInfoRequest()).WaitAsync(Wait);

        var next = Send(new GetStatusRequest());
        await ExpectSent("getcommands", "getstatus");
        _socket.Deliver(CommandList, """{"message": "status", "hasScore": true}""");

        Assert.That(((StatusResponse?)await next.WaitAsync(Wait))?.HasScore, Is.True);
    }

    [Test]
    public async Task RequestsAfterAQueuedMarker_DoNotSendAnother()
    {
        await Abandon(new GetFlowsRequest());

        var first = Send(new GetFlowsRequest());
        await ExpectSent("getappinfo", "getflows");

        var second = Send(new GetFlowsRequest());
        await ExpectSent("getflows");

        _socket.Deliver(AppInfo, Flows(2), Flows(3));

        Assert.Multiple(async () =>
        {
            Assert.That(await ScoreIdOf(first), Is.EqualTo(2));
            Assert.That(await ScoreIdOf(second), Is.EqualTo(3));
        });
    }

    [Test]
    public async Task PartialStatusAfterAnAbandonedStatusRequest_IsStillMerged()
    {
        _socket.Deliver("""{"message": "status", "hasScore": true}""");
        Assert.That(SpinWait.SpinUntil(() => _context.CurrentStatus?.HasScore == true, Wait), Is.True);
        await Abandon(new GetStatusRequest());

        _socket.Deliver("""{"message": "status", "canUndo": true}""");
        SpinWait.SpinUntil(() => _context.CurrentStatus?.CanUndo == true, Wait);

        Assert.Multiple(() =>
        {
            Assert.That(_context.CurrentStatus?.CanUndo, Is.True);
            Assert.That(_context.CurrentStatus?.HasScore, Is.True);
        });
    }

    [Test]
    public async Task Disconnect_SendsNoMarkerRequest()
    {
        await Abandon(new GetFlowsRequest());

        _ = Send(new DisconnectRequest(), timeout: 100);

        await ExpectSent("disconnect");
    }

    private static string Flows(int openScoreId)
        => $$"""{"message":"flowslist","openScoreID":{{openScoreId}},"flows":[]}""";

    // SendAsync blocks while it waits for the response, so it runs on another thread.
    private Task<IDoricoResponse?> Send(
        IDoricoRequest request,
        CancellationToken cancellationToken = default,
        int timeout = 5000)
        => Task.Run(() => _context.SendAsync(request, cancellationToken, timeout));

    private async Task Abandon(DoricoRequestBase request, bool cancel = false)
    {
        using var cancellation = new CancellationTokenSource();
        var response = Send(request, cancellation.Token, cancel ? 5000 : 50);
        await _socket.NextSent();

        if (cancel)
        {
            await cancellation.CancelAsync();
        }

        await response.WaitAsync(Wait);
        Assert.That(request.IsAborted, Is.True);
    }

    private async Task ExpectSent(params string[] messageIds)
    {
        foreach (var messageId in messageIds)
        {
            Assert.That(await _socket.NextSent(), Does.Contain($"\"{messageId}\""));
        }
    }

    private void VerifyLogged(LogLevel level, string message, Type? exceptionType = null)
        => _logger.Verify(x => x.Log(
                level,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state.ToString() == message),
                It.Is<Exception?>(ex => exceptionType == null ? ex == null : ex != null && ex.GetType() == exceptionType),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);

    private static async Task<int> ScoreIdOf(Task<IDoricoResponse?> response)
        => ((FlowsListResponse?)await response.WaitAsync(Wait))!.OpenScoreID;

    private sealed class FakeSocket : IClientWebSocketWrapper
    {
        private readonly Channel<string?> _incoming = Channel.CreateUnbounded<string?>();
        private readonly Channel<string> _sent = Channel.CreateUnbounded<string>();

        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _sendsInProgress;

        public bool FailNextSend { get; set; }

        /// <summary>The next send is recorded, then doesn't complete until <see cref="ReleaseSend"/>.</summary>
        public bool HoldNextSend { get; set; }

        private volatile bool _aborted;

        public WebSocketState State => _aborted ? WebSocketState.Aborted : WebSocketState.Open;

        public void AssertSocketOpen()
        {
            if (_aborted)
            {
                throw new WebSocketException("The WebSocket has been aborted.");
            }
        }

        public Task ConnectAsync(Uri uri, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription) => Task.CompletedTask;

        public async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage,
            CancellationToken cancellationToken)
        {
            // Like ClientWebSocket, which allows only one send at a time.
            if (Interlocked.Increment(ref _sendsInProgress) > 1)
            {
                Interlocked.Decrement(ref _sendsInProgress);
                throw new InvalidOperationException("There is already one outstanding 'SendAsync' call.");
            }

            try
            {
                if (FailNextSend)
                {
                    FailNextSend = false;
                    throw new WebSocketException("send failed");
                }

                _sent.Writer.TryWrite(Encoding.UTF8.GetString(buffer));

                if (HoldNextSend)
                {
                    HoldNextSend = false;

                    try
                    {
                        await _release.Task.WaitAsync(cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        // Like ClientWebSocket, cancelling a send part way through aborts the socket.
                        _aborted = true;
                        throw;
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref _sendsInProgress);
            }
        }

        public void ReleaseSend() => _release.TrySetResult();

        public async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer,
            CancellationToken cancellationToken)
        {
            var message = await _incoming.Reader.ReadAsync(cancellationToken);

            if (message == null)
            {
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true,
                    WebSocketCloseStatus.NormalClosure, "Closed");
            }

            var count = Encoding.UTF8.GetBytes(message, buffer);
            return new WebSocketReceiveResult(count, WebSocketMessageType.Text, true);
        }

        public bool HasUnreadSent => _sent.Reader.TryPeek(out _);

        public async Task<string> NextSent()
        {
            using var timeout = new CancellationTokenSource(Wait);
            return await _sent.Reader.ReadAsync(timeout.Token);
        }

        public void Deliver(params string[] messages)
        {
            foreach (var message in messages)
            {
                _incoming.Writer.TryWrite(message);
            }
        }

        public void Close() => _incoming.Writer.TryWrite(null);
    }
}
