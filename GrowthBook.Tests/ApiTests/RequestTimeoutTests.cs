using System;
using System.Collections.Generic;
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
    // Far above the one second the tests configure, and below the 60 seconds that used to be fixed.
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

        await initialize.Should().ThrowAsync<OperationCanceledException>();
        await refresh.Should().ThrowAsync<OperationCanceledException>();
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
        var growthBook = new GrowthBook(new Context
        {
            ApiHost = server.Url,
            ClientKey = "sdk-test",
            RemoteEval = remoteEval,
            HttpRequestTimeoutInSeconds = 0,
            Attributes = JObject.Parse(@"{ ""id"": ""user-1"" }")
        });

        var load = growthBook.LoadFeaturesWithResult(cancellationToken: passNone ? CancellationToken.None : null);

        await server.WaitForRequest();
        load.IsCompleted.Should().BeFalse();

        growthBook.Dispose();

        (await Within(load)).Success.Should().BeFalse();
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
    /// The timeout covers opening the stream, not its lifetime: an event that arrives long after it must be read.
    /// </summary>
    [Fact]
    public async Task AStreamOutlivesTheTimeout()
    {
        var listener = new HttpListener();
        var url = $"http://127.0.0.1:{FreePort()}";

        listener.Prefixes.Add(url + "/");
        listener.Start();

        try
        {
            var streams = 0;

            _ = Task.Run(async () =>
            {
                while (listener.IsListening)
                {
                    var context = await listener.GetContextAsync();

                    _ = Task.Run(async () =>
                    {
                        if (!context.Request.Url.AbsolutePath.Contains("/sub/"))
                        {
                            context.Response.Headers[HttpHeaders.ServerSentEvents.Key] = HttpHeaders.ServerSentEvents.EnabledValue;
                            await Write(context, @"{ ""features"": { ""flag"": { ""defaultValue"": false } } }");
                            context.Response.Close();
                            return;
                        }

                        Interlocked.Increment(ref streams);
                        context.Response.SendChunked = true;
                        await Write(context, ": connected\n\n");
                        await Task.Delay(2500);
                        await Write(context, "data: { \"features\": { \"flag\": { \"defaultValue\": true } } }\n\n");
                    });
                }
            });

            using var client = new GrowthBookClient(new Options
            {
                ApiHost = url,
                ClientKey = "sdk-test",
                BackgroundSync = true,
                HttpRequestTimeoutInSeconds = 1
            });

            (await client.InitializeAsync()).Success.Should().BeTrue();

            var user = new UserContext { Attributes = JObject.Parse(@"{ ""id"": ""user-1"" }") };
            var deadline = DateTime.UtcNow + Patience;

            while (!client.IsOn("flag", user) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }

            client.IsOn("flag", user).Should().BeTrue("the event came on a connection that had been open for longer than the timeout");
            Volatile.Read(ref streams).Should().Be(1, "the connection must not have been dropped and opened again");
        }
        finally
        {
            listener.Close();
        }
    }

    private static async Task Write(HttpListenerContext context, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);

        await context.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
        await context.Response.OutputStream.FlushAsync();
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

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);

        probe.Start();

        var port = ((IPEndPoint)probe.LocalEndpoint).Port;

        probe.Stop();

        return port;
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
        }

        public void Dispose()
        {
            _accepted?.Dispose();
            _listener.Stop();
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
