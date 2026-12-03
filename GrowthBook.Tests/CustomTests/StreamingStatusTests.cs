using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Api;
using GrowthBook.MultiUser;
using GrowthBook.MultiUser.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Newtonsoft.Json.Linq;
using Xunit;

namespace GrowthBook.Tests.CustomTests;

/// <summary>
/// Covers reporting whether background streaming is actually running. Setting it up can fail in ways
/// an application cannot otherwise notice - the API may not support it, the connection may never come
/// up - and those failures were caught and logged. Logged is not the same as visible here: when the
/// caller supplies no logger factory the SDK builds one with no providers, so the message goes nowhere
/// and the application quietly serves a payload that never updates.
/// </summary>
public class StreamingStatusTests : UnitTest
{
    private sealed class StubWorker : IGrowthBookFeatureRefreshWorker
    {
        public void Cancel() { }

        public Task<IDictionary<string, Feature>> RefreshCacheFromApi(CancellationToken? cancellationToken = null)
            => Task.FromResult<IDictionary<string, Feature>>(new Dictionary<string, Feature>());
    }

    private sealed class StreamingWorker : IGrowthBookFeatureRefreshWorker, IStreamingStatusSource
    {
        public StreamingWorker(StreamingStatus status) => StreamingStatus = status;

        public StreamingStatus StreamingStatus { get; }

        public void Cancel() { }

        public Task<IDictionary<string, Feature>> RefreshCacheFromApi(CancellationToken? cancellationToken = null)
            => Task.FromResult<IDictionary<string, Feature>>(new Dictionary<string, Feature>());
    }

    private static FeatureRepository RepositoryWith(IGrowthBookFeatureRefreshWorker worker) =>
        new FeatureRepository(NullLogger<FeatureRepository>.Instance, new InMemoryFeatureCache(60), worker);

    private static FeatureRefreshWorker WorkerWith(bool preferServerSentEvents) =>
        new FeatureRefreshWorker(
            NullLogger<FeatureRefreshWorker>.Instance,
            new HttpClientFactory(requestTimeoutInSeconds: 5),
            new GrowthBookConfigurationOptions
            {
                ApiHost = "https://cdn.growthbook.io",
                ClientKey = "test-key",
                PreferServerSentEvents = preferServerSentEvents
            },
            new InMemoryFeatureCache(60));

    [Fact]
    public void StreamingThatWasNeverAskedForReportsDisabled()
    {
        using var worker = WorkerWith(preferServerSentEvents: false);

        worker.StreamingStatus.State.Should().Be(StreamingState.Disabled);
        worker.StreamingStatus.Reason.Should().BeNull();
        worker.StreamingStatus.IsActive.Should().BeFalse();
    }

    [Fact]
    public void StreamingThatWasAskedForStartsOutPending()
    {
        using var worker = WorkerWith(preferServerSentEvents: true);

        worker.StreamingStatus.State.Should().Be(StreamingState.Pending,
            "nothing has been loaded yet, so whether the API supports it is still unknown");
        worker.StreamingStatus.IsActive.Should().BeFalse();
    }

    [Fact]
    public void AnUnavailableStatusCarriesAReason()
    {
        var status = StreamingStatus.Unavailable("the API did not report support for server sent events");

        status.State.Should().Be(StreamingState.Unavailable);
        status.Reason.Should().Be("the API did not report support for server sent events");
        status.IsActive.Should().BeFalse();
        status.ToString().Should().Contain("did not report support",
            "the reason has to survive into the text, since that is what ends up in a log or an assertion message");
    }

    [Fact]
    public void AnUnavailableStatusWithoutAReasonStillSaysSomething()
    {
        StreamingStatus.Unavailable(null).Reason.Should().Be("unknown reason");
    }

    [Fact]
    public void TheRepositoryForwardsWhatTheWorkerReports()
    {
        var repository = RepositoryWith(new StreamingWorker(StreamingStatus.Unavailable("connection refused")));

        repository.StreamingStatus.State.Should().Be(StreamingState.Unavailable);
        repository.StreamingStatus.Reason.Should().Be("connection refused");
    }

    [Fact]
    public void AWorkerThatReportsNothingReadsAsUnknown()
    {
        var repository = RepositoryWith(new StubWorker());

        repository.StreamingStatus.State.Should().Be(StreamingState.Unknown,
            "Disabled would claim streaming was not asked for, which the SDK cannot know about a custom worker");
    }

    [Fact]
    public void TheFacadeSurfacesTheStatus()
    {
        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = RepositoryWith(new StreamingWorker(StreamingStatus.Unavailable("the API did not report support")))
        });

        growthBook.StreamingStatus.State.Should().Be(StreamingState.Unavailable);
        growthBook.StreamingStatus.Reason.Should().Be("the API did not report support");
    }

    [Fact]
    public void AnActiveStatusReportsItself()
    {
        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = RepositoryWith(new StreamingWorker(StreamingStatus.Active))
        });

        growthBook.StreamingStatus.IsActive.Should().BeTrue();
        growthBook.StreamingStatus.Reason.Should().BeNull();
    }

    [Fact]
    public void ACustomRepositoryThatReportsNothingReadsAsUnknown()
    {
        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = Substitute.For<IGrowthBookFeatureRepository>()
        });

        growthBook.StreamingStatus.State.Should().Be(StreamingState.Unknown);
    }

    [Fact]
    public void TheClientWithACustomRepositoryThatReportsNothingReadsAsUnknown()
    {
        using var client = new GrowthBookClient(new Options
        {
            ClientKey = "test-key",
            LoggerFactory = NullLoggerFactory.Instance,
            FeatureRepository = Substitute.For<IGrowthBookFeatureRepository>()
        });

        client.StreamingStatus.State.Should().Be(StreamingState.Unknown);
    }

    [Fact]
    public void TheInstanceDoesNotCountItsOwnStreamingAsRequested()
    {
        using var growthBook = new GrowthBook(new Context { ClientKey = "test-key" });

        var repository = typeof(GrowthBook).GetField("_featureRepository", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(growthBook);
        var worker = typeof(FeatureRepository).GetField("_backgroundRefreshWorker", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(repository);
        var config = (GrowthBookConfigurationOptions)typeof(FeatureRefreshWorker).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(worker);

        config.PreferServerSentEvents.Should().BeTrue();
        config.StreamingRequested.Should().BeFalse(
            "GrowthBook prefers streaming without the application asking, so an API without it is not a misconfiguration to warn about");
    }

    [Fact]
    public void IGrowthBookItselfIsUnchanged()
    {
        typeof(IGrowthBook).GetProperty(nameof(IStreamingStatusSource.StreamingStatus)).Should().BeNull(
            "netstandard2.0 has no default interface members, so a new member would break every implementation of IGrowthBook");
    }

    [Fact]
    public void TheClientSurfacesTheStatus()
    {
        using var client = new GrowthBookClient(new Options
        {
            ClientKey = "test-key",
            LoggerFactory = NullLoggerFactory.Instance,
            FeatureRepository = RepositoryWith(new StreamingWorker(StreamingStatus.Unavailable("the API did not report support")))
        });

        client.StreamingStatus.State.Should().Be(StreamingState.Unavailable);
        client.StreamingStatus.Reason.Should().Be("the API did not report support");
    }

    [Fact]
    public void ItIsReachableThroughTheInterface()
    {
        using IGrowthBook growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = RepositoryWith(new StreamingWorker(StreamingStatus.Unavailable("no support")))
        });

        growthBook.Should().BeAssignableTo<IStreamingStatusSource>(
            "an application holding IGrowthBook from DI reaches the status with a type check");

        ((IStreamingStatusSource)growthBook).StreamingStatus.IsActive.Should().BeFalse();
    }

    /// <summary>
    /// Serves a features payload, optionally without the header that advertises streaming support.
    /// </summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly bool _advertisesStreaming;

        public StubHandler(bool advertisesStreaming) => _advertisesStreaming = advertisesStreaming;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"features\":{\"flag\":{\"defaultValue\":true}}}")
            };

            if (_advertisesStreaming)
            {
                response.Headers.Add(HttpHeaders.ServerSentEvents.Key, HttpHeaders.ServerSentEvents.EnabledValue);
            }

            return Task.FromResult(response);
        }
    }

    private sealed class StubHttpClientFactory : HttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public StubHttpClientFactory(HttpMessageHandler handler) : base(requestTimeoutInSeconds: 5) => _handler = handler;

        protected internal override HttpClient CreateClient(Func<HttpClient, HttpClient> configure) =>
            configure(new HttpClient(_handler, disposeHandler: false));
    }

    private static FeatureRefreshWorker RealWorker(bool advertisesStreaming, ILogger<FeatureRefreshWorker> logger = null, HttpMessageHandler handler = null, bool streamingRequested = true) =>
        new FeatureRefreshWorker(
            logger ?? NullLogger<FeatureRefreshWorker>.Instance,
            new StubHttpClientFactory(handler ?? new StubHandler(advertisesStreaming)),
            new GrowthBookConfigurationOptions
            {
                ApiHost = "https://cdn.growthbook.io",
                ClientKey = "test-key",
                PreferServerSentEvents = true,
                StreamingRequested = streamingRequested
            },
            new InMemoryFeatureCache(60));

    [Fact]
    public async Task AnApiThatDoesNotSupportStreamingIsReportedWithItsReason()
    {
        using var worker = RealWorker(advertisesStreaming: false);

        await worker.RefreshCacheFromApi();

        worker.StreamingStatus.State.Should().Be(StreamingState.Unavailable,
            "the caller asked for streaming and is not getting it - that used to leave no trace a caller could read");
        worker.StreamingStatus.Reason.Should().Contain("did not report support");
        worker.StreamingStatus.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task StreamingStaysPendingUntilSomethingIsLoaded()
    {
        using var worker = RealWorker(advertisesStreaming: false);

        worker.StreamingStatus.State.Should().Be(StreamingState.Pending);

        await worker.RefreshCacheFromApi();

        worker.StreamingStatus.State.Should().Be(StreamingState.Unavailable,
            "the answer is only known once the API has replied");
    }

    [Fact]
    public async Task AnApiThatSupportsStreamingIsNotReportedAsUnavailable()
    {
        using var worker = RealWorker(advertisesStreaming: true);

        await worker.RefreshCacheFromApi();

        worker.StreamingStatus.State.Should().NotBe(StreamingState.Unavailable,
            "support was advertised, so nothing here is a misconfiguration to report");
    }

    [Fact]
    public async Task AnUnsupportedApiIsWarnedAboutOnce()
    {
        var logger = new WarningLogger();
        using var worker = RealWorker(advertisesStreaming: false, logger);

        await worker.RefreshCacheFromApi();
        await worker.RefreshCacheFromApi();
        await worker.RefreshCacheFromApi();

        logger.Warnings.Should().ContainSingle(x => x.Contains("did not report support"),
            "every refresh finds the same reason, and repeating it would flood the log");
    }

    [Fact]
    public async Task AnUnsupportedApiIsNotWarnedAboutWhenStreamingWasNotRequested()
    {
        var logger = new WarningLogger();
        using var worker = RealWorker(advertisesStreaming: false, logger, streamingRequested: false);

        await worker.RefreshCacheFromApi();

        worker.StreamingStatus.State.Should().Be(StreamingState.Unavailable);
        worker.StreamingStatus.Reason.Should().Contain("did not report support");
        logger.Warnings.Should().BeEmpty("nobody opted in, so a plan or proxy without streaming is not a misconfiguration");
    }

    [Fact]
    public async Task AReconnectIsNotWarnedAbout()
    {
        var logger = new WarningLogger();
        var handler = new StreamingHandler(closesStreams: true);
        using var worker = RealWorker(advertisesStreaming: true, logger, handler);

        await worker.RefreshCacheFromApi();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (worker.StreamingStatus.Reason?.Contains("being retried") != true && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        worker.StreamingStatus.Reason.Should().Contain("being retried");
        logger.Warnings.Should().BeEmpty("proxies drop long-lived connections routinely and the client comes back on its own");
    }

    [Fact]
    public async Task AStreamThatNeverOpensIsWarnedAboutWithItsCause()
    {
        var logger = new WarningLogger();
        var handler = new StreamingHandler(rejectsStreamsWith: System.Net.HttpStatusCode.Forbidden);
        using var worker = RealWorker(advertisesStreaming: true, logger, handler);

        await worker.RefreshCacheFromApi();
        await WaitForReason(worker, "could not be opened");

        worker.StreamingStatus.Reason.Should().Contain("could not be opened").And.Contain("Forbidden");
        logger.Warnings.Should().ContainSingle().Which.Should().Contain("could not be opened");
        logger.Causes.Should().ContainSingle().Which.Should().Contain("Forbidden", "the warning has to say why the stream is not running");
    }

    [Fact]
    public async Task AStreamThatNeverOpensIsNotWarnedAboutWhenStreamingWasNotRequested()
    {
        var logger = new WarningLogger();
        var handler = new StreamingHandler(rejectsStreamsWith: System.Net.HttpStatusCode.Forbidden);
        using var worker = RealWorker(advertisesStreaming: true, logger, handler, streamingRequested: false);

        await worker.RefreshCacheFromApi();
        await WaitForReason(worker, "could not be opened");

        worker.StreamingStatus.Reason.Should().Contain("could not be opened");
        logger.Warnings.Should().BeEmpty("nobody opted in, so the status carries it but nothing is warned");
    }

    [Fact]
    public async Task TheClientWarnsWhenItsStreamNeverOpens()
    {
        var logger = new WarningLogger();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(new WorkerLoggerProvider(logger)));
        var handler = new StreamingHandler(rejectsStreamsWith: System.Net.HttpStatusCode.Forbidden);

        using var client = new GrowthBookClient(new Options
        {
            ClientKey = "test-key",
            BackgroundSync = true,
            LoggerFactory = loggerFactory,
            HttpClientFactory = new StubHttpClientFactory(handler)
        });

        await client.InitializeAsync();
        await WaitForReason(client, "could not be opened");

        client.StreamingStatus.Reason.Should().Contain("could not be opened").And.Contain("Forbidden");
        logger.Warnings.Should().ContainSingle("BackgroundSync is a real opt-in").Which.Should().Contain("could not be opened");
        logger.Causes.Should().ContainSingle().Which.Should().Contain("Forbidden");
    }

    private static async Task WaitForReason(IStreamingStatusSource source, string reason)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (source.StreamingStatus.Reason?.Contains(reason) != true && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
    }

    private sealed class WorkerLoggerProvider : ILoggerProvider
    {
        private readonly WarningLogger _workerLogger;

        public WorkerLoggerProvider(WarningLogger workerLogger) => _workerLogger = workerLogger;

        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(FeatureRefreshWorker).FullName ? _workerLogger : NullLogger.Instance;

        public void Dispose() { }
    }

    [Fact]
    public void AReasonIsWarnedAboutOnceWhateverTheErrorSays()
    {
        var logger = new WarningLogger();
        using var worker = RealWorker(advertisesStreaming: true, logger);
        var report = typeof(FeatureRefreshWorker).GetMethod("ReportStreamingUnavailable", BindingFlags.Instance | BindingFlags.NonPublic);

        report.Invoke(worker, new object[] { "the connection could not be opened", new HttpRequestException("host one refused"), true });
        report.Invoke(worker, new object[] { "the connection could not be opened", new HttpRequestException("host two timed out"), true });

        logger.Warnings.Should().ContainSingle("the reason is the same even though the error text differs");
        worker.StreamingStatus.Reason.Should().Be("the connection could not be opened (host two timed out)");
    }

    [Fact]
    public async Task StoppingTheWorkerIsNotWarnedAbout()
    {
        var logger = new WarningLogger();
        var handler = new StreamingHandler();
        var worker = RealWorker(advertisesStreaming: true, logger, handler);

        await worker.RefreshCacheFromApi();
        (await Task.WhenAny(handler.StreamRequested, Task.Delay(TimeSpan.FromSeconds(10)))).Should().BeSameAs(handler.StreamRequested);

        worker.Dispose();

        logger.Warnings.Should().BeEmpty("the application stopped streaming itself, so nothing is wrong");
        worker.StreamingStatus.IsActive.Should().BeFalse();
        worker.StreamingStatus.Reason.Should().Contain("stopped");
    }

    /// <summary>
    /// Serves features that advertise streaming, and holds the stream open until it is cancelled.
    /// </summary>
    private sealed class StreamingHandler : HttpMessageHandler
    {
        private readonly bool _closesStreams;
        private readonly System.Net.HttpStatusCode? _rejectsStreamsWith;
        private readonly TaskCompletionSource<bool> _streamRequested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        public StreamingHandler(bool closesStreams = false, System.Net.HttpStatusCode? rejectsStreamsWith = null)
        {
            _closesStreams = closesStreams;
            _rejectsStreamsWith = rejectsStreamsWith;
        }

        public Task StreamRequested => _streamRequested.Task;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.RequestUri.AbsolutePath.Contains("/sub/"))
            {
                var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"features\":{\"flag\":{\"defaultValue\":true}}}")
                };
                response.Headers.Add(HttpHeaders.ServerSentEvents.Key, HttpHeaders.ServerSentEvents.EnabledValue);

                return response;
            }

            _streamRequested.TrySetResult(true);

            if (_rejectsStreamsWith is System.Net.HttpStatusCode rejection)
            {
                return new HttpResponseMessage(rejection);
            }

            if (_closesStreams)
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(string.Empty) };
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);

            throw new OperationCanceledException(cancellationToken);
        }
    }

    private sealed class WarningLogger : ILogger<FeatureRefreshWorker>
    {
        private readonly List<string> _warnings = new List<string>();
        private readonly List<string> _causes = new List<string>();

        public IReadOnlyList<string> Causes
        {
            get
            {
                lock (_warnings)
                {
                    return _causes.ToArray();
                }
            }
        }

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_warnings)
                {
                    return _warnings.ToArray();
                }
            }
        }

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel != LogLevel.Warning)
            {
                return;
            }

            lock (_warnings)
            {
                _warnings.Add(formatter(state, exception));
                _causes.Add(exception?.Message);
            }
        }
    }

    [Fact]
    public void AConsumerCanBuildAStatusOfTheirOwn()
    {
        // A custom IStreamingStatusSource has to be able to report one, so the constructor and the
        // three ready-made values are part of the public surface.
        var built = new StreamingStatus(StreamingState.Unavailable, "my own reason");

        built.State.Should().Be(StreamingState.Unavailable);
        built.Reason.Should().Be("my own reason");

        new StreamingStatus(StreamingState.Active).Reason.Should().BeNull();
        StreamingStatus.Disabled.State.Should().Be(StreamingState.Disabled);
        StreamingStatus.Pending.State.Should().Be(StreamingState.Pending);
        StreamingStatus.Active.IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task AnUnsupportedApiKeepsItsReasonAfterTheClientIsDisconnected()
    {
        // EnsureCorrectRefreshModeIsActive calls Disconnect() in the very branch that has just recorded
        // why streaming is unavailable. Mapping SSEConnectionStatus.Disconnected onto a status would
        // therefore overwrite the specific reason with a vaguer one on the next line.
        using var worker = RealWorker(advertisesStreaming: false);

        await worker.RefreshCacheFromApi();
        await worker.RefreshCacheFromApi();

        worker.StreamingStatus.State.Should().Be(StreamingState.Unavailable);
        worker.StreamingStatus.Reason.Should().Contain("did not report support",
            "a second refresh goes through the disconnect path again and must not blur why streaming is off");
    }

    [Fact]
    public void ADisconnectedConnectionIsUnavailableRatherThanDisabled()
    {
        // Disabled means streaming was never asked for. Reporting it for a connection that merely
        // closed would tell a caller who did ask for streaming that they did not.
        var closed = StreamingStatus.Unavailable("the connection is closed");

        closed.State.Should().NotBe(StreamingState.Disabled);
        closed.State.Should().Be(StreamingState.Unavailable);
        closed.Reason.Should().NotBeNull("a caller needs to be able to tell 'off' from 'asked for and broken'");
    }

    [Fact]
    public void AReconnectingConnectionIsReportedAsUnavailable()
    {
        var retrying = StreamingStatus.Unavailable("the connection dropped and is being retried");

        retrying.IsActive.Should().BeFalse("updates are not arriving while it reconnects");
        retrying.Reason.Should().Contain("being retried",
            "which distinguishes it from a connection that gave up for good");
    }
}
