using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Api;
using GrowthBook.MultiUser;
using GrowthBook.MultiUser.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Xunit;

namespace GrowthBook.Tests.CustomTests;

/// <summary>
/// Covers reading back which host and key an instance or client was configured with, which
/// consumers need for diagnostics and health checks and had no supported way to reach.
/// </summary>
public class ApiInfoTests : UnitTest
{
    private const string Host = "https://cdn.example.com";
    private const string Key = "sdk-abc123";
    private const string DecryptionKey = "Zvwv/+uhpFDznZ6SX28Yjg==";

    private static GrowthBook NewInstance(string apiHost = Host, string clientKey = Key) => new GrowthBook(new Context
    {
        ApiHost = apiHost,
        ClientKey = clientKey,
        DecryptionKey = DecryptionKey
    });

    private static GrowthBookClient NewClient(string apiHost) => new GrowthBookClient(new Options
    {
        ApiHost = apiHost,
        ClientKey = Key,
        DecryptionKey = DecryptionKey,
        LoggerFactory = NullLoggerFactory.Instance
    });

    [Fact]
    public void ItReportsTheConfiguredHostAndKey()
    {
        using var growthBook = NewInstance();

        var info = growthBook.GetApiInfo();

        info.ApiHost.Should().Be(Host);
        info.ClientKey.Should().Be(Key);
    }

    [Fact]
    public void TrailingSlashesAreTrimmedFromTheHost()
    {
        using var growthBook = NewInstance($"{Host}///");

        growthBook.GetApiInfo().ApiHost.Should().Be(Host);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AnUnsetHostIsReportedAsTheDefaultHost(string apiHost)
    {
        using var growthBook = NewInstance(apiHost);

        growthBook.GetApiInfo().ApiHost.Should().Be("https://cdn.growthbook.io");
    }

    [Fact]
    public void AnUnsetClientKeyIsReportedAsEmpty()
    {
        using var growthBook = NewInstance(clientKey: null);

        growthBook.GetApiInfo().ClientKey.Should().BeEmpty();
        growthBook.GetClientKey().Should().BeEmpty();
    }

    [Fact]
    public void GetClientKeyAgreesWithApiInfo()
    {
        using var growthBook = NewInstance();

        growthBook.GetClientKey().Should().Be(growthBook.GetApiInfo().ClientKey);
    }

    [Fact]
    public void ItIsReachableThroughTheSeparateInterface()
    {
        using IGrowthBook growthBook = NewInstance();

        growthBook.Should().BeAssignableTo<IGrowthBookApiInfoSource>(
            "a DI-injected consumer only sees IGrowthBook and asks for this with a type check");

        ((IGrowthBookApiInfoSource)growthBook).GetClientKey().Should().Be(Key);
    }

    [Fact]
    public void TheClientReportsItsHostAndKey()
    {
        using var client = NewClient($"{Host}/");

        var info = client.GetApiInfo();

        info.ApiHost.Should().Be(Host);
        info.ClientKey.Should().Be(Key);
        client.GetClientKey().Should().Be(Key);
    }

    [Fact]
    public void TheClientReportsTheDefaultHostWhenNoneIsSet()
    {
        using var client = NewClient(null);

        client.GetApiInfo().ApiHost.Should().Be("https://cdn.growthbook.io");
    }

    [Fact]
    public void NoValueCarriesTheDecryptionKey()
    {
        using var growthBook = NewInstance();
        using var client = NewClient(Host);

        JsonConvert.SerializeObject(growthBook.GetApiInfo()).Should().NotContain(DecryptionKey,
            "the whole value is meant to be safe to log");
        JsonConvert.SerializeObject(client.GetApiInfo()).Should().NotContain(DecryptionKey,
            "the whole value is meant to be safe to log");
    }

    [Fact]
    public void NoPropertyIsNamedForASecret()
    {
        var forbidden = new[] { "decryption", "secret", "password" };

        var offenders = typeof(ApiInfo).GetProperties()
            .Where(property => forbidden.Any(word => property.Name.ToLowerInvariant().Contains(word)))
            .Select(property => property.Name);

        offenders.Should().BeEmpty("adding a secret to a type meant for logging must not pass quietly");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task AWorkerWithNoHostFetchesFromTheDefaultHost(string apiHost)
    {
        var handler = new RecordingHandler();
        using var worker = new FeatureRefreshWorker(
            NullLogger<FeatureRefreshWorker>.Instance,
            new RecordingHttpClientFactory(handler),
            new GrowthBookConfigurationOptions { ApiHost = apiHost, ClientKey = Key, PreferServerSentEvents = false },
            new InMemoryFeatureCache(60));

        await worker.RefreshCacheFromApi();

        handler.RequestedUris.Should().ContainSingle()
            .Which.Should().Be($"https://cdn.growthbook.io/api/features/{Key}");
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://cdn.example.com//")]
    public async Task TheClientFetchesFromTheHostItReports(string apiHost)
    {
        var handler = new RecordingHandler();
        using var client = new GrowthBookClient(new Options
        {
            ApiHost = apiHost,
            ClientKey = Key,
            BackgroundSync = false,
            LoggerFactory = NullLoggerFactory.Instance,
            HttpClientFactory = new RecordingHttpClientFactory(handler)
        });

        await client.InitializeAsync();

        handler.RequestedUris.Should().ContainSingle()
            .Which.Should().Be($"{client.GetApiInfo().ApiHost}/api/features/{Key}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://cdn.example.com/")]
    public void AnInstanceFetchesFromTheHostItReports(string apiHost)
    {
        var endpoints = new EndpointLogger();
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(endpoints);
        });

        using var growthBook = new GrowthBook(new Context { ApiHost = apiHost, ClientKey = Key, LoggerFactory = loggerFactory });

        endpoints.FeaturesEndpoints.Should().ContainSingle()
            .Which.Should().Be($"{growthBook.GetApiInfo().ApiHost}/api/features/{Key}");
    }

    [Fact]
    public void ChangingTheContextAfterConstructionDoesNotChangeTheReportedValues()
    {
        var context = new Context { ApiHost = Host, ClientKey = Key };
        using var growthBook = new GrowthBook(context);

        context.ApiHost = "https://other.example.com";
        context.ClientKey = "sdk-other";

        growthBook.GetApiInfo().ApiHost.Should().Be(Host, "features are still fetched from the host the instance was built with");
        growthBook.GetClientKey().Should().Be(Key);
    }

    [Fact]
    public void ChangingTheOptionsAfterConstructionDoesNotChangeTheReportedValues()
    {
        var options = new Options { ApiHost = Host, ClientKey = Key, LoggerFactory = NullLoggerFactory.Instance };
        using var client = new GrowthBookClient(options);

        options.ApiHost = "https://other.example.com";
        options.ClientKey = "sdk-other";

        client.GetApiInfo().ApiHost.Should().Be(Host, "features are still fetched from the host the client was built with");
        client.GetClientKey().Should().Be(Key);
    }

    [Fact]
    public void ACustomSourceCanBuildApiInfoWithTheSameRules()
    {
        var constructor = typeof(ApiInfo).GetConstructor(new[] { typeof(string), typeof(string) });

        constructor.Should().NotBeNull("a decorator or a test fake implementing IGrowthBookApiInfoSource has to return one");
        constructor.IsPublic.Should().BeTrue("a decorator or a test fake implementing IGrowthBookApiInfoSource has to return one");

        var info = (ApiInfo)constructor.Invoke(new object[] { "", null });
        info.ApiHost.Should().Be("https://cdn.growthbook.io");
        info.ClientKey.Should().BeEmpty();
    }

    [Fact]
    public void EveryDefaultHostIsTheReportedDefault()
    {
        new GrowthBookConfigurationOptions().ApiHost.Should().Be(ApiInfo.DefaultApiHost);
        new Options().ApiHost.Should().Be(ApiInfo.DefaultApiHost);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> RequestedUris { get; } = new List<string>();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (RequestedUris)
            {
                RequestedUris.Add(request.RequestUri.ToString());
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"features\":{}}") });
        }
    }

    private sealed class RecordingHttpClientFactory : HttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public RecordingHttpClientFactory(HttpMessageHandler handler) => _handler = handler;

        protected internal override HttpClient CreateClient(Func<HttpClient, HttpClient> configure)
            => configure(new HttpClient(_handler, disposeHandler: false));
    }

    private sealed class EndpointLogger : ILoggerProvider, ILogger
    {
        public List<string> FeaturesEndpoints { get; } = new List<string>();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (state is IEnumerable<KeyValuePair<string, object>> values
                && formatter(state, exception).StartsWith("Features GrowthBook API endpoint:"))
            {
                lock (FeaturesEndpoints)
                {
                    FeaturesEndpoints.Add(values.First(value => value.Key == "FeaturesApiEndpoint").Value as string);
                }
            }
        }

        public void Dispose() { }
    }
}
