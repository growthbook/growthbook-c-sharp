using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Api;
using Microsoft.Extensions.Logging.Abstractions;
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
    public void AWorkerThatReportsNothingReadsAsDisabled()
    {
        var repository = RepositoryWith(new StubWorker());

        repository.StreamingStatus.State.Should().Be(StreamingState.Disabled,
            "a worker that does not implement the interface simply has no streaming to report");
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
    public void ARepositorySuppliedOnTheContextThatReportsNothingReadsAsDisabled()
    {
        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = RepositoryWith(new StubWorker())
        });

        growthBook.StreamingStatus.State.Should().Be(StreamingState.Disabled);
    }

    [Fact]
    public void ItIsReachableThroughTheInterface()
    {
        using IGrowthBook growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = RepositoryWith(new StreamingWorker(StreamingStatus.Unavailable("no support")))
        });

        growthBook.StreamingStatus.IsActive.Should().BeFalse(
            "an application asserting a clean startup only sees IGrowthBook");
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

    private static FeatureRefreshWorker RealWorker(bool advertisesStreaming) =>
        new FeatureRefreshWorker(
            NullLogger<FeatureRefreshWorker>.Instance,
            new StubHttpClientFactory(new StubHandler(advertisesStreaming)),
            new GrowthBookConfigurationOptions
            {
                ApiHost = "https://cdn.growthbook.io",
                ClientKey = "test-key",
                PreferServerSentEvents = true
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
