using System.Linq;
using FluentAssertions;
using GrowthBook.MultiUser;
using GrowthBook.MultiUser.Configuration;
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
}
