using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Api;
using GrowthBook.Api.SSE;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GrowthBook.Tests.ApiTests;

/// <summary>
/// Covers the SSE reconnect lifecycle. The repo had no working SSE coverage - the one integration test
/// is skipped - so these drive <see cref="SSEClient"/> directly through a controllable fake transport.
/// </summary>
public class SSELifecycleTests
{
    /// <summary>
    /// Serves SSE responses on demand so a test can decide what each connection attempt does: end the
    /// stream cleanly, fail outright, or deliver data. Records the time of every attempt so tests can
    /// assert on the gap between reconnects.
    /// </summary>
    private sealed class ScriptedSseHandler : HttpMessageHandler
    {
        private readonly Func<int, string> _bodyForAttempt;

        public ScriptedSseHandler(Func<int, string> bodyForAttempt) => _bodyForAttempt = bodyForAttempt;

        public List<DateTime> AttemptTimestamps { get; } = new List<DateTime>();
        public int AttemptCount => AttemptTimestamps.Count;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (AttemptTimestamps)
            {
                AttemptTimestamps.Add(DateTime.UtcNow);
            }

            var body = _bodyForAttempt(AttemptCount);

            if (body == null)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }

            // An empty body is a stream the server accepted and closed immediately - the case that used to
            // spin the reconnect loop with no delay.
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(body)))
            });
        }
    }

    /// <summary>
    /// Serves the same body for a fixed number of attempts and then blocks until cancelled, so that a
    /// client failing to back off is counted rather than allowed to spin.
    /// </summary>
    private sealed class StopAnsweringAfterSseHandler : HttpMessageHandler
    {
        private readonly string _body;
        private readonly int _stopAfter;
        private int _attempts;

        public StopAnsweringAfterSseHandler(string body, int stopAfter)
        {
            _body = body;
            _stopAfter = stopAfter;
        }

        public int AttemptCount => Volatile.Read(ref _attempts);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var attempt = Interlocked.Increment(ref _attempts);

            if (attempt > _stopAfter)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(_body)))
            };
        }
    }

    private sealed class SingleHandlerHttpClientFactory : HttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public SingleHandlerHttpClientFactory(HttpMessageHandler handler) => _handler = handler;

        protected internal override HttpClient CreateClient(Func<HttpClient, HttpClient> configure)
            => configure(new HttpClient(_handler, disposeHandler: false));
    }

    private static SSEClient CreateClient(HttpMessageHandler handler)
        => new SSEClient(
            NullLogger<SSEClient>.Instance,
            new SingleHandlerHttpClientFactory(handler),
            "http://localhost/sub/test-key",
            null,
            ConfiguredClients.ServerSentEventsApiClient);

    private static int GetCurrentRetryAttempt(SSEClient client)
        => (int)typeof(SSEClient)
            .GetField("_currentRetryAttempt", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .GetValue(client);

    private static int GetRetryTimeMs(SSEClient client)
        => (int)typeof(SSEClient)
            .GetField("_retryTimeMs", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .GetValue(client);

    /// <summary>
    /// Shrinks the backoff so that several reconnect cycles fit inside a test. Set directly rather than
    /// through a <c>retry:</c> directive, which the client floors on the way in.
    /// </summary>
    private static void SetRetryTimeMs(SSEClient client, int retryTimeMs)
        => typeof(SSEClient)
            .GetField("_retryTimeMs", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .SetValue(client, retryTimeMs);

    /// <summary>
    /// Delivers a payload on the first read and then throws, standing in for the ordinary case of a
    /// connection that streams fine for a while before the network drops it.
    /// </summary>
    private sealed class DataThenErrorStream : Stream
    {
        private readonly byte[] _payload;
        private bool _delivered;

        public DataThenErrorStream(string payload) => _payload = Encoding.UTF8.GetBytes(payload);

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_delivered)
            {
                throw new IOException("connection dropped after streaming");
            }

            _delivered = true;

            var length = Math.Min(count, _payload.Length);
            Array.Copy(_payload, 0, buffer, offset, length);

            return length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class DataThenErrorHandler : HttpMessageHandler
    {
        private readonly string _payload;
        private int _attemptCount;

        public DataThenErrorHandler(string payload) => _payload = payload;

        public int AttemptCount => Volatile.Read(ref _attemptCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _attemptCount);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new DataThenErrorStream(_payload))
            });
        }
    }

    [Fact]
    public async Task AConnectionThatDeliveredDataBeforeDroppingRestartsTheBackoff()
    {
        // The regression the reviewer caught: the retry counter used to be reset only when
        // ProcessStreamAsync *returned*, so a connection that streamed successfully and then threw never
        // reset it. Ordinary network drops would then accumulate - even days apart - and each reconnect
        // would wait longer than the one before it despite every connection having worked.
        var handler = new DataThenErrorHandler("data: {\"features\":{}}\n\n");
        using var client = CreateClient(handler);
        using var cancellation = new CancellationTokenSource();

        SetRetryTimeMs(client, 1);

        var connectTask = client.ConnectAsync(cancellation.Token);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (handler.AttemptCount < 4 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        var retryAttemptAfterSeveralDrops = GetCurrentRetryAttempt(client);

        cancellation.Cancel();

        try
        {
            await connectTask;
        }
        catch (OperationCanceledException)
        {
        }

        handler.AttemptCount.Should().BeGreaterThanOrEqualTo(4, "because each productive-then-dropped connection should be retried");
        // Read between the reset and the increment the counter is legitimately 0, and read after both it
        // is 1. What must never happen is it climbing with the number of drops.
        retryAttemptAfterSeveralDrops.Should().BeLessThanOrEqualTo(1,
            "because every connection delivered data, so the counter must be reset each time instead of climbing and stretching the delay");
        client.ConnectionStatus.Should().NotBe(SSEConnectionStatus.Failed, "because the client must not give up on connections that are actually working");
    }

    [Fact]
    public async Task ACleanStreamCloseDoesNotCauseAHotReconnectLoop()
    {
        // Every attempt is accepted and closed straight away. Before the fix this ran as fast as the
        // transport could answer, because a clean close raised no exception and the retry counter was
        // reset on every successful connect, so the backoff never applied.
        var handler = new ScriptedSseHandler(_ => string.Empty);
        using var client = CreateClient(handler);
        using var cancellation = new CancellationTokenSource();

        var connectTask = client.ConnectAsync(cancellation.Token);

        await Task.Delay(1500);
        cancellation.Cancel();

        try
        {
            await connectTask;
        }
        catch (OperationCanceledException)
        {
            // Expected when cancelling mid-backoff.
        }

        // Asserted on the gaps rather than on a count within the wait: a busy runner can resume this test
        // seconds late, after a legitimate reconnect. The shortest backoff is _retryTimeMs (3s) times a jitter
        // of at least 1, so no two attempts may be closer than that. Before the fix the gaps were near zero
        // and the attempts ran into the thousands.
        List<DateTime> attempts;

        lock (handler.AttemptTimestamps)
        {
            attempts = handler.AttemptTimestamps.ToList();
        }

        attempts.Should().NotBeEmpty();

        for (var i = 1; i < attempts.Count; i++)
        {
            (attempts[i] - attempts[i - 1]).Should().BeGreaterThan(TimeSpan.FromMilliseconds(2900),
                $"because a backoff has to sit between reconnects, but attempts {i} and {i + 1} of {attempts.Count} came {(attempts[i] - attempts[i - 1]).TotalMilliseconds:F0}ms apart");
        }
    }

    [Fact]
    public async Task CancellingStopsReconnectingAndReportsDisconnected()
    {
        var handler = new ScriptedSseHandler(_ => string.Empty);
        using var client = CreateClient(handler);
        using var cancellation = new CancellationTokenSource();

        var connectTask = client.ConnectAsync(cancellation.Token);
        await Task.Delay(200);

        cancellation.Cancel();

        try
        {
            await connectTask;
        }
        catch (OperationCanceledException)
        {
        }

        var attemptsAtCancellation = handler.AttemptCount;

        await Task.Delay(1500);

        handler.AttemptCount.Should().Be(attemptsAtCancellation, "because cancellation must stop the reconnect loop for good");
        client.ConnectionStatus.Should().Be(SSEConnectionStatus.Disconnected);
    }

    [Fact]
    public async Task DisconnectStopsAnActiveConnection()
    {
        var handler = new ScriptedSseHandler(_ => string.Empty);
        using var client = CreateClient(handler);

        var connectTask = client.ConnectAsync(CancellationToken.None);
        await Task.Delay(200);

        client.Disconnect();

        try
        {
            await connectTask;
        }
        catch (OperationCanceledException)
        {
        }

        var attemptsAtDisconnect = handler.AttemptCount;

        await Task.Delay(1500);

        handler.AttemptCount.Should().Be(attemptsAtDisconnect, "because Disconnect has to stop the reconnect loop, not just the current request");
        client.ConnectionStatus.Should().Be(SSEConnectionStatus.Disconnected);
    }

    [Fact]
    public async Task DeliveredEventsStillReachListeners()
    {
        // Guards the fix against over-correcting: reconnect throttling must not stop real events arriving.
        var handler = new ScriptedSseHandler(attempt => attempt == 1
            ? "data: {\"features\":{}}\n\n"
            : string.Empty);

        using var client = CreateClient(handler);
        using var cancellation = new CancellationTokenSource();

        var received = new List<string>();
        var receivedSignal = new ManualResetEventSlim(false);

        client.AddEventListener(null, sseEvent =>
        {
            if (sseEvent.HasData)
            {
                received.Add(sseEvent.Data);
                receivedSignal.Set();
            }

            return Task.CompletedTask;
        });

        var connectTask = client.ConnectAsync(cancellation.Token);

        receivedSignal.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("because the event on the first attempt should be delivered");
        cancellation.Cancel();

        try
        {
            await connectTask;
        }
        catch (OperationCanceledException)
        {
        }

        received.Should().ContainSingle();
        received[0].Should().Contain("features");
    }

    [Fact]
    public async Task ReconnectDiscardsAnIncompleteEventFromThePreviousStream()
    {
        const string Payload = "{\"features\":{}}";
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var handler = new ScriptedSseHandler(attempt =>
        {
            if (attempt == 1)
                return "data: {";

            if (attempt == 2)
                return $"data: {Payload}\n\n";

            cancellation.Cancel();
            return string.Empty;
        });
        using var client = CreateClient(handler);
        SetRetryTimeMs(client, 1);

        var received = new List<string>();
        client.AddEventListener(null, sseEvent =>
        {
            received.Add(sseEvent.Data);
            return Task.CompletedTask;
        });

        await client.ConnectAsync(cancellation.Token);

        received.Should().Equal(Payload);
    }

    [Fact]
    public async Task AZeroRetryDirectiveStillThrottlesReconnects()
    {
        // A server is allowed to ask for retry: 0, and this one asks on every connection and then closes
        // the stream. Taking it literally multiplied every backoff by zero, so each disconnect reconnected
        // immediately and the loop ran as fast as the transport could answer. The old additive jitter hid
        // this by adding up to a second of its own; the jitter is a multiplier now and cannot.
        // The handler stops answering after a handful of attempts. A client that is not backing off never
        // yields here - Task.Delay(0) completes synchronously, so the reconnect loop holds its thread and
        // starves the pool the test itself needs. Bounding the transport makes the regression fail in
        // milliseconds instead of hanging the run.
        var handler = new StopAnsweringAfterSseHandler("retry: 0\ndata: {\"features\":{}}\n\n", stopAfter: 5);
        using var client = CreateClient(handler);
        using var cancellation = new CancellationTokenSource();

        var connectTask = client.ConnectAsync(cancellation.Token);

        await Task.Delay(1500);
        cancellation.Cancel();

        try
        {
            await connectTask;
        }
        catch (OperationCanceledException)
        {
        }

        GetRetryTimeMs(client).Should().BeGreaterThanOrEqualTo(1000,
            "because a reconnection time of zero is not one the client can honour without hammering the API");

        handler.AttemptCount.Should().BeLessThanOrEqualTo(3,
            $"because every disconnect still has to wait out a backoff, but the transport was hit {handler.AttemptCount} times in 1.5s");
    }

    [Theory]
    [InlineData("retry: -5000\ndata: {}\n\n")]
    [InlineData("retry: +5000\ndata: {}\n\n")]
    [InlineData("retry: 5000.5\ndata: {}\n\n")]
    public void ARetryDirectiveThatIsNotPlainDigitsIsIgnored(string eventString)
    {
        // Only ASCII digits are a reconnection time per the specification. A signed value used to parse,
        // and a negative one reaches Task.Delay through a code path with no catch around it, which throws
        // ArgumentOutOfRangeException and ends the reconnect loop for the lifetime of the process.
        var sseEvent = SSEEventParser.ParseEvent(eventString);

        sseEvent.RetryTime.Should().BeNull();
    }

    [Fact]
    public void APlainRetryDirectiveIsStillHonoured()
    {
        var sseEvent = SSEEventParser.ParseEvent("retry: 5000\ndata: {}\n\n");

        sseEvent.RetryTime.Should().Be(5000);
    }

    private static int InvokeCalculateRetryDelay(SSEClient client, int currentRetryAttempt, int retryTimeMs)
    {
        var type = typeof(SSEClient);
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;

        type.GetField("_currentRetryAttempt", flags).SetValue(client, currentRetryAttempt);
        type.GetField("_retryTimeMs", flags).SetValue(client, retryTimeMs);

        return (int)type.GetMethod("CalculateRetryDelay", flags).Invoke(client, null);
    }

    [Fact]
    public void TheReconnectDelayNeverExceedsTheCeilingNoMatterHowLongTheOutageLasts()
    {
        // The reference SDK caps its backoff at 5 minutes and has no attempt limit, so the delay must
        // saturate rather than grow without bound - otherwise a long outage would push the next attempt
        // years out and the missing attempt limit would be meaningless.
        const int Ceiling = 5 * 60 * 1000;

        using var client = CreateClient(new ScriptedSseHandler(_ => null));

        foreach (var attempt in new[] { 1, 5, 10, 25, 100, 1000, int.MaxValue })
        {
            var delay = InvokeCalculateRetryDelay(client, attempt, 3000);

            delay.Should().BePositive($"because attempt {attempt} still has to schedule a retry");
            delay.Should().BeLessThanOrEqualTo(Ceiling, $"because attempt {attempt} must be capped, not extrapolated");
        }
    }

    [Fact]
    public void TheReconnectDelayIsJitteredSoClientsDoNotRetryInLockstep()
    {
        // Jitter is proportional in the reference SDK rather than a flat offset, so the spread stays
        // meaningful as the delay grows. A flat offset on top of a multi-minute wait would let every client
        // pointed at the same host reconnect in one burst.
        using var client = CreateClient(new ScriptedSseHandler(_ => null));

        var delays = new HashSet<int>();

        for (var i = 0; i < 40; i++)
        {
            delays.Add(InvokeCalculateRetryDelay(client, 6, 3000));
        }

        delays.Should().HaveCountGreaterThan(1, "because a fixed delay would make every client reconnect at the same moment");
        delays.Min().Should().BeGreaterThanOrEqualTo(3000 * 32, "because the jitter multiplies the backoff rather than replacing it");
    }

    [Fact]
    public void TheReconnectDelayStaysJitteredOnceItReachesTheCeiling()
    {
        // Capping after the jitter would pin every client to the ceiling once the backoff reached it, so a long
        // outage would keep them all retrying on the same schedule.
        const int Ceiling = 5 * 60 * 1000;

        using var client = CreateClient(new ScriptedSseHandler(_ => null));

        foreach (var attempt in new[] { 8, 25, 1000, int.MaxValue })
        {
            var delays = new HashSet<int>();

            for (var i = 0; i < 40; i++)
            {
                delays.Add(InvokeCalculateRetryDelay(client, attempt, 3000));
            }

            delays.Should().HaveCountGreaterThan(1, $"because attempt {attempt} is past the ceiling, where clients still have to spread out");
            delays.Max().Should().BeLessThanOrEqualTo(Ceiling, $"because attempt {attempt} must stay within the ceiling");
            delays.Min().Should().BeGreaterThanOrEqualTo(Ceiling / 2, $"because the spread at attempt {attempt} must not cut the wait by more than half");
        }
    }

    [Fact]
    public async Task TheClientKeepsRetryingPastTheAttemptCountThatUsedToMakeItGiveUp()
    {
        const int OldGiveUpLimit = 10;

        var handler = new ScriptedSseHandler(_ => null);
        using var client = CreateClient(handler);
        using var cancellation = new CancellationTokenSource();

        // A 1ms base keeps the exponential curve small enough to fit many attempts into the test.
        SetRetryTimeMs(client, 1);

        var connectTask = client.ConnectAsync(cancellation.Token);

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (handler.AttemptCount <= OldGiveUpLimit && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        var attemptsBeforeCancelling = handler.AttemptCount;
        var statusWhileDown = client.ConnectionStatus;

        cancellation.Cancel();

        try
        {
            await connectTask;
        }
        catch (OperationCanceledException)
        {
        }

        attemptsBeforeCancelling.Should().BeGreaterThan(OldGiveUpLimit,
            "because there is no attempt limit - a client that stops after a fixed number of failures never recovers from an outage that outlasts it");
        statusWhileDown.Should().NotBe(SSEConnectionStatus.Failed,
            "because a connection that is down is Reconnecting; Failed was a terminal state nothing could leave");
    }

    /// <summary>
    /// Stays open and idle after headers are returned, completing a pending read only when
    /// the read's cancellation token fires or the stream is disposed.
    /// </summary>
    private sealed class IdleSseStream : Stream
    {
        private readonly TaskCompletionSource<int> _disposed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var cancelTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = cancellationToken.Register(() => cancelTcs.TrySetCanceled(cancellationToken));

            var completed = await Task.WhenAny(_disposed.Task, cancelTcs.Task).ConfigureAwait(false);
            return await completed.ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _disposed.TrySetException(new ObjectDisposedException(nameof(IdleSseStream)));
            }

            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class IdleSseHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new IdleSseStream())
            });
        }
    }

    [Fact]
    public async Task DisconnectStopsConnectAsyncWhileStreamIsIdle()
    {
        using var client = CreateClient(new IdleSseHandler());
        var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<Exception>();

        client.ConnectionStatusChanged += status =>
        {
            if (status == SSEConnectionStatus.Connected)
            {
                connected.TrySetResult(true);
            }
        };
        client.ConnectionError += ex => errors.Add(ex);

        var connectTask = client.ConnectAsync(CancellationToken.None);

        (await Task.WhenAny(connected.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().Be(connected.Task,
            "because the SSE client should reach Connected before Disconnect is called");

        client.Disconnect();

        var finished = await Task.WhenAny(connectTask, Task.Delay(TimeSpan.FromSeconds(2)));
        finished.Should().Be(connectTask, "because Disconnect() must interrupt an idle stream read instead of hanging");

        await connectTask;

        client.ConnectionStatus.Should().Be(SSEConnectionStatus.Disconnected);
        errors.Should().BeEmpty("because a clean Disconnect() must not surface a connection error");
    }

    [Fact]
    public async Task CancellingTokenStopsConnectAsyncWhileStreamIsIdle()
    {
        using var client = CreateClient(new IdleSseHandler());
        using var cancellation = new CancellationTokenSource();
        var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<Exception>();

        client.ConnectionStatusChanged += status =>
        {
            if (status == SSEConnectionStatus.Connected)
            {
                connected.TrySetResult(true);
            }
        };
        client.ConnectionError += ex => errors.Add(ex);

        var connectTask = client.ConnectAsync(cancellation.Token);

        (await Task.WhenAny(connected.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().Be(connected.Task,
            "because the SSE client should reach Connected before cancellation");

        cancellation.Cancel();

        var finished = await Task.WhenAny(connectTask, Task.Delay(TimeSpan.FromSeconds(2)));
        finished.Should().Be(connectTask, "because cancelling the token must interrupt an idle stream read instead of hanging");

        await connectTask;

        client.ConnectionStatus.Should().Be(SSEConnectionStatus.Disconnected);
        errors.Should().BeEmpty("because cancelling the connection must not surface a connection error");
    }
}
