using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Api;
using GrowthBook.Evaluation;
using GrowthBook.Exceptions;
using GrowthBook.Extensions;
using GrowthBook.MultiUser;
using GrowthBook.MultiUser.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace GrowthBook.Tests.ApiTests;

/// <summary>
/// Covers the request timeout on both clients, against a server that accepts connections and never answers, and
/// what a load that failed looks like to the caller.
/// </summary>
public class RequestTimeoutTests
{
    // Far above the timeouts the tests configure, and below the 60 seconds that used to be fixed.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadingFeaturesGivesUpAfterTheTimeoutAndKeepsTheFeaturesHeld(bool remoteEval)
    {
        using var server = new SilentServer();
        using var growthBook = new GrowthBook(new Context
        {
            ApiHost = server.Url,
            ClientKey = "sdk-test",
            RemoteEval = remoteEval,
            HttpRequestTimeoutInSeconds = 1,
            Attributes = JObject.Parse(@"{ ""id"": ""user-1"" }"),
            Features = new Dictionary<string, Feature> { ["flag"] = new Feature { DefaultValue = true } }
        });

        var result = await Within(growthBook.LoadFeaturesWithResult());

        result.Success.Should().BeFalse();
        result.Exception.Should().NotBeNull();
        result.ErrorMessage.Should().NotContain("disposed");
        growthBook.IsOn("flag").Should().BeTrue("a load that timed out must not drop the features already in use");
    }

    [Fact]
    public async Task TheClientReportsATimeoutAsAFailedLoad()
    {
        using var server = new SilentServer();
        using var client = new GrowthBookClient(ClientOptions(server, timeoutInSeconds: 1));

        var initialized = await Within(client.InitializeAsync());

        initialized.Success.Should().BeFalse();
        initialized.Exception.Should().BeAssignableTo<OperationCanceledException>();

        (await Within(client.RefreshFeaturesAsync())).Success.Should().BeFalse();
    }

    [Fact]
    public async Task TheCallersOwnCancellationIsStillThrown()
    {
        using var server = new SilentServer();
        using var client = new GrowthBookClient(ClientOptions(server, timeoutInSeconds: 0));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        Func<Task> initialize = () => Within(client.InitializeAsync(cancellation.Token));
        Func<Task> refresh = () => Within(client.RefreshFeaturesAsync(cancellation.Token));

        (await initialize.Should().ThrowAsync<TaskCanceledException>()).Which.CancellationToken.Should().Be(cancellation.Token);
        (await refresh.Should().ThrowAsync<TaskCanceledException>()).Which.CancellationToken.Should().Be(cancellation.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheCallersOwnTokenEndsALoadOfAnInstance(bool remoteEval)
    {
        using var server = new SilentServer();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        using var growthBook = new GrowthBook(new Context
        {
            ApiHost = server.Url,
            ClientKey = "sdk-test",
            RemoteEval = remoteEval,
            HttpRequestTimeoutInSeconds = 0
        });

        (await Within(growthBook.LoadFeaturesWithResult(cancellationToken: cancellation.Token))).Success.Should().BeFalse();
    }

    /// <summary>
    /// The caller gets the features in the cache and never hears of the refresh, so the log is the only place left.
    /// </summary>
    [Fact]
    public async Task ARefreshInTheBackgroundThatTimesOutIsLogged()
    {
        using var server = new SilentServer();
        var log = new WarningLog();
        var cache = new InMemoryFeatureCache(cacheExpirationInSeconds: 0);

        await cache.RefreshWith(new Dictionary<string, Feature> { ["flag"] = new Feature { DefaultValue = true } });

        using var growthBook = new GrowthBook(new Context
        {
            ApiHost = server.Url,
            ClientKey = "sdk-test",
            FeatureCache = cache,
            HttpRequestTimeoutInSeconds = 1,
            LoggerFactory = log
        });

        (await Within(growthBook.LoadFeaturesWithResult())).Success.Should().BeTrue();
        growthBook.IsOn("flag").Should().BeTrue();

        var deadline = DateTime.UtcNow + Patience;

        while (log.Lines.IsEmpty && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        log.Lines.Should().Contain(line => line.StartsWith("Error") && line.Contains("timed out"));
    }

    [Fact]
    public async Task DisposingTheClientEndsALoadThatHasNoTimeout()
    {
        using var server = new SilentServer();
        var client = new GrowthBookClient(ClientOptions(server, timeoutInSeconds: 0));

        var load = client.InitializeAsync();

        await server.WaitForRequest();
        load.IsCompleted.Should().BeFalse();

        client.Dispose();

        (await Within(load)).Success.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DisposingAnInstanceEndsALoadThatHasNoTimeout(bool remoteEval, bool passNone)
    {
        using var server = new SilentServer();
        var log = new WarningLog();
        var growthBook = new GrowthBook(new Context
        {
            ApiHost = server.Url,
            ClientKey = "sdk-test",
            RemoteEval = remoteEval,
            HttpRequestTimeoutInSeconds = 0,
            Attributes = JObject.Parse(@"{ ""id"": ""user-1"" }"),
            LoggerFactory = log
        });

        var load = growthBook.LoadFeaturesWithResult(cancellationToken: passNone ? CancellationToken.None : null);

        await server.WaitForRequest();
        load.IsCompleted.Should().BeFalse();

        growthBook.Dispose();

        (await Within(load)).Success.Should().BeFalse();
        log.Lines.Should().NotContain(line => line.StartsWith("Error"), "disposing an instance is not an error");
    }

    [Fact]
    public async Task DisposingAnInstanceEndsARefreshInTheBackground()
    {
        using var server = new SilentServer();
        var cache = new InMemoryFeatureCache(cacheExpirationInSeconds: 0);

        await cache.RefreshWith(new Dictionary<string, Feature> { ["flag"] = new Feature { DefaultValue = true } });

        var growthBook = new GrowthBook(new Context
        {
            ApiHost = server.Url,
            ClientKey = "sdk-test",
            FeatureCache = cache,
            HttpRequestTimeoutInSeconds = 0
        });

        (await Within(growthBook.LoadFeaturesWithResult())).Success.Should().BeTrue();
        await server.WaitForRequest();

        growthBook.Dispose();

        await server.WaitForDisconnect();
    }

    [Fact]
    public async Task DisposingAnInstanceEndsAnEvaluationNobodyWaitsFor()
    {
        using var server = new SilentServer();
        var log = new WarningLog();
        var growthBook = new GrowthBook(new Context
        {
            ApiHost = server.Url,
            ClientKey = "sdk-test",
            RemoteEval = true,
            HttpRequestTimeoutInSeconds = 0,
            LoggerFactory = log
        });

        var evaluation = growthBook.SetRemoteGroupIds(new[] { "group-1" });

        await server.WaitForRequest();
        growthBook.Dispose();

        (await Task.WhenAny(evaluation, Task.Delay(Patience))).Should().BeSameAs(evaluation);
        await evaluation;
        log.Lines.Should().NotContain(line => line.StartsWith("Error") || line.Contains("Failed to trigger"));
    }

    [Fact]
    public async Task AFailureAfterDisposeIsStillReported()
    {
        var log = new WarningLog();
        var answer = new TaskCompletionSource<IDictionary<string, Feature>>();
        var repository = Substitute.For<IGrowthBookFeatureRepository>();

        repository.GetFeaturesWithContext(default, default, default).ReturnsForAnyArgs(answer.Task);

        var growthBook = new GrowthBook(new Context
        {
            ApiHost = "https://growthbook.test",
            ClientKey = "sdk-test",
            RemoteEval = true,
            FeatureRepository = repository,
            LoggerFactory = log
        });

        var load = growthBook.LoadFeaturesWithResult();
        var evaluation = growthBook.SetRemoteGroupIds(new[] { "group-1" });

        growthBook.Dispose();
        answer.SetException(new FeatureLoadException("the store is down", 500));

        (await Within(load)).StatusCode.Should().Be(500);
        await evaluation;
        log.Lines.Should().Contain(line => line.StartsWith("Error") && line.Contains("the store is down"))
            .And.Contain(line => line.Contains("Failed to trigger"));
    }

    /// <summary>
    /// A supplied repository can be shared and can go on refreshing after it answered, so disposing one client must
    /// not cancel the token it was given.
    /// </summary>
    [Fact]
    public async Task DisposingAClientDoesNotCancelASuppliedRepository()
    {
        CancellationToken? given = null;
        var repository = Substitute.For<IGrowthBookFeatureRepository>();

        repository.GetFeatures(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(call =>
            {
                given = call.Arg<CancellationToken?>();
                return Task.FromResult<IDictionary<string, Feature>>(new Dictionary<string, Feature>());
            });

        using var cancellation = new CancellationTokenSource();
        var client = new GrowthBookClient(new Options { FeatureRepository = repository });

        await client.InitializeAsync(cancellation.Token);
        client.Dispose();

        given.Should().Be(cancellation.Token);
        given.Value.IsCancellationRequested.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnInstancePassesOnlyTheCallersTokenToASuppliedRepository(bool remoteEval)
    {
        var given = new List<CancellationToken?>();
        var repository = Substitute.For<IGrowthBookFeatureRepository>();

        Task<IDictionary<string, Feature>> Answer(CancellationToken? token)
        {
            given.Add(token);
            return Task.FromResult<IDictionary<string, Feature>>(new Dictionary<string, Feature>());
        }

        repository.GetFeatures(default, default).ReturnsForAnyArgs(call => Answer(call.Arg<CancellationToken?>()));
        repository.GetFeaturesWithContext(default, default, default).ReturnsForAnyArgs(call => Answer(call.Arg<CancellationToken?>()));

        using var growthBook = new GrowthBook(new Context
        {
            ApiHost = "https://growthbook.test",
            ClientKey = "sdk-test",
            RemoteEval = remoteEval,
            FeatureRepository = repository
        });

        await growthBook.LoadFeatures(cancellationToken: CancellationToken.None);

        if (remoteEval)
        {
            await growthBook.SetRemoteGroupIds(new[] { "group-1" });
        }

        given.Should().Equal(remoteEval ? new CancellationToken?[] { CancellationToken.None, null } : new CancellationToken?[] { CancellationToken.None });
    }

    [Fact]
    public async Task TheClientReportsAnHttpErrorAndKeepsTheFeaturesHeld()
    {
        var status = HttpStatusCode.OK;
        var options = ClientOptions(server: null, timeoutInSeconds: 60);

        options.HttpClientFactory = new RespondingHttpClientFactory(() => new HttpResponseMessage(status)
        {
            Content = new StringContent(@"{ ""features"": { ""flag"": { ""defaultValue"": true } } }", Encoding.UTF8, "application/json")
        });

        using var client = new GrowthBookClient(options);

        (await client.InitializeAsync()).Success.Should().BeTrue();

        status = HttpStatusCode.InternalServerError;

        var result = await client.RefreshFeaturesAsync();

        result.Success.Should().BeFalse();
        result.StatusCode.Should().Be(500);
        result.Exception.Should().BeOfType<FeatureLoadException>();
        client.GetFeatures().Should().ContainKey("flag");
    }

    [Fact]
    public async Task TheClientReportsANetworkFailure()
    {
        var options = ClientOptions(server: null, timeoutInSeconds: 60);

        options.HttpClientFactory = new RespondingHttpClientFactory(() => throw new HttpRequestException("connection refused"));

        using var client = new GrowthBookClient(options);

        var result = await client.InitializeAsync();

        result.Success.Should().BeFalse();
        result.Exception.Should().BeOfType<HttpRequestException>();
    }

    /// <summary>
    /// The client no longer throws, so failing fast has to take the exception off the result, or startup would
    /// fail without saying which status the API answered with.
    /// </summary>
    [Fact]
    public void FailingFastAtStartupStillThrowsWhatTheLoadThrew()
    {
        var options = ClientOptions(server: null, timeoutInSeconds: 60);

        options.ThrowOnInitializationFailure = true;
        options.HttpClientFactory = new RespondingHttpClientFactory(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        using var provider = new ServiceCollection().AddGrowthBookClient(options).BuildServiceProvider();

        provider.Invoking(p => p.GetRequiredService<GrowthBookClient>())
            .Should().Throw<FeatureLoadException>().Which.StatusCode.Should().Be(503);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public void AnInvalidTimeoutIsRejectedWhenTheInstanceIsBuilt(int timeoutInSeconds)
    {
        Action growthBook = () => new GrowthBook(new Context { HttpRequestTimeoutInSeconds = timeoutInSeconds });
        Action client = () => new GrowthBookClient(ClientOptions(server: null, timeoutInSeconds));

        growthBook.Should().Throw<ArgumentOutOfRangeException>();
        client.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void TheFactoryAppliesTheTimeoutAndZeroMeansNoLimit()
    {
        TimeoutOf(new HttpClientFactory()).Should().Be(TimeSpan.FromSeconds(60));
        TimeoutOf(new HttpClientFactory(5)).Should().Be(TimeSpan.FromSeconds(5));
        TimeoutOf(new HttpClientFactory(0)).Should().Be(Timeout.InfiniteTimeSpan);
        TimeoutOf(new HttpClientFactory(int.MaxValue / 1000)).Should().Be(TimeSpan.FromSeconds(int.MaxValue / 1000));
    }

    /// <summary>
    /// Remote evaluation used to replace an infinite timeout with 30 seconds, which would leave 0 without effect.
    /// </summary>
    [Fact]
    public async Task RemoteEvaluationLeavesAnInfiniteTimeoutAlone()
    {
        HttpClient used = null;
        var factory = new RespondingHttpClientFactory(
            () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(@"{ ""features"": {} }") },
            created => used = created);

        await new RemoteEvaluationService(NullLogger<RemoteEvaluationService>.Instance, factory)
            .EvaluateAsync("https://growthbook.test", "sdk-test", new RemoteEvaluationRequest());

        used.Timeout.Should().Be(Timeout.InfiniteTimeSpan);
    }

    [Fact]
    public void TheTimeoutDefaultsToSixtySecondsAndSurvivesCloning()
    {
        new Context().HttpRequestTimeoutInSeconds.Should().Be(60);
        new Context { HttpRequestTimeoutInSeconds = 5 }.Clone().HttpRequestTimeoutInSeconds.Should().Be(5);
    }

    /// <summary>
    /// The timeout covers opening the stream, not its lifetime: an event that arrives after it must be read.
    /// </summary>
    [Fact]
    public async Task AStreamOutlivesTheTimeout()
    {
        using var server = new StreamingServer();
        using var client = new GrowthBookClient(new Options
        {
            ApiHost = server.Url,
            ClientKey = "sdk-test",
            BackgroundSync = true,
            HttpRequestTimeoutInSeconds = 3
        });

        (await client.InitializeAsync()).Success.Should().BeTrue();

        var user = new UserContext { Attributes = JObject.Parse(@"{ ""id"": ""user-1"" }") };
        var deadline = DateTime.UtcNow + Patience;

        while (!client.IsOn("flag", user) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        client.IsOn("flag", user).Should().BeTrue("the event came on a connection that had been open for longer than the timeout");
        server.Streams.Should().Be(1, "the connection must not have been dropped and opened again");
    }

    private static Options ClientOptions(SilentServer server, int timeoutInSeconds) => new Options
    {
        ApiHost = server?.Url ?? "https://growthbook.test",
        ClientKey = "sdk-test",
        LoggerFactory = NullLoggerFactory.Instance,
        HttpRequestTimeoutInSeconds = timeoutInSeconds
    };

    private static TimeSpan TimeoutOf(HttpClientFactory factory)
    {
        using var client = factory.CreateClient(ConfiguredClients.DefaultApiClient);

        return client.Timeout;
    }

    private static async Task<FeatureLoadResult> Within(Task<FeatureLoadResult> load)
    {
        (await Task.WhenAny(load, Task.Delay(Patience))).Should().BeSameAs(load, "the load has to give up on its own");

        return await load;
    }

    /// <summary>
    /// Accepts connections, through the listen backlog, and never answers on them.
    /// </summary>
    private sealed class SilentServer : IDisposable
    {
        private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);

        private TcpClient _accepted;

        public SilentServer() => _listener.Start();

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public async Task WaitForRequest()
        {
            var accept = _listener.AcceptTcpClientAsync();

            (await Task.WhenAny(accept, Task.Delay(Patience))).Should().BeSameAs(accept, "the request has to reach the server");
            _accepted = await accept;
            await _accepted.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(Patience);
        }

        public async Task WaitForDisconnect()
        {
            var closed = _accepted.GetStream().CopyToAsync(Stream.Null);

            (await Task.WhenAny(closed, Task.Delay(Patience))).Should().BeSameAs(closed, "the request has to end");
        }

        public void Dispose()
        {
            _accepted?.Dispose();
            _listener.Stop();
        }
    }

    /// <summary>
    /// Answers a feature request at once, and a stream with one event after four seconds.
    /// </summary>
    /// <remarks>Not an HttpListener, whose first use can block for seconds while it looks up the host name.</remarks>
    private sealed class StreamingServer : IDisposable
    {
        private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);

        private int _streams;

        public StreamingServer()
        {
            _listener.Start();
            _ = Task.Run(AcceptConnections);
        }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public int Streams => Volatile.Read(ref _streams);

        public void Dispose() => _listener.Stop();

        private async Task AcceptConnections()
        {
            while (true)
            {
                _ = Answer(await _listener.AcceptTcpClientAsync());
            }
        }

        private async Task Answer(TcpClient connection)
        {
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream);
            using var writer = new StreamWriter(stream) { AutoFlush = true };

            var isStream = (await reader.ReadLineAsync()).Contains("/sub/");

            while (!string.IsNullOrEmpty(await reader.ReadLineAsync()))
            {
            }

            if (!isStream)
            {
                await writer.WriteAsync($"HTTP/1.1 200 OK\r\n{HttpHeaders.ServerSentEvents.Key}: {HttpHeaders.ServerSentEvents.EnabledValue}\r\nConnection: close\r\n\r\n");
                await writer.WriteAsync(@"{ ""features"": { ""flag"": { ""defaultValue"": false } } }");
                return;
            }

            Interlocked.Increment(ref _streams);
            await writer.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\n\r\n: connected\n\n");
            await Task.Delay(4000);
            await writer.WriteAsync("data: { \"features\": { \"flag\": { \"defaultValue\": true } } }\n\n");
            await reader.ReadLineAsync();
        }
    }

    /// <summary>
    /// Keeps what is logged as a warning or worse.
    /// </summary>
    private sealed class WarningLog : ILoggerFactory, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new ConcurrentQueue<string>();

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Lines.Enqueue($"{logLevel}: {formatter(state, exception)}");
            }
        }

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Creates clients without a timeout that answer every request with what the script returns.
    /// </summary>
    private sealed class RespondingHttpClientFactory : HttpClientFactory
    {
        private readonly Func<HttpResponseMessage> _respond;
        private readonly Action<HttpClient> _onCreated;

        public RespondingHttpClientFactory(Func<HttpResponseMessage> respond, Action<HttpClient> onCreated = null)
        {
            _respond = respond;
            _onCreated = onCreated;
        }

        protected internal override HttpClient CreateClient(Func<HttpClient, HttpClient> configure)
        {
            var client = new HttpClient(new Handler(_respond)) { Timeout = Timeout.InfiniteTimeSpan };

            _onCreated?.Invoke(client);

            return configure(client);
        }

        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpResponseMessage> _respond;

            public Handler(Func<HttpResponseMessage> respond) => _respond = respond;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(_respond());
        }
    }
}
