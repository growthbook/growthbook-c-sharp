using System.Linq;
using FluentAssertions;
using Newtonsoft.Json;
using Xunit;

namespace GrowthBook.Tests.CustomTests;

/// <summary>
/// Covers reading back which endpoint and key an instance was configured with, which
/// consumers need for diagnostics and health checks and had no supported way to reach.
/// </summary>
public class ApiInfoTests : UnitTest
{
    private const string Host = "https://cdn.example.com";
    private const string Key = "sdk-abc123";
    private const string DecryptionKey = "Zvwv/+uhpFDznZ6SX28Yjg==";

    private static GrowthBook NewInstance(string apiHost = Host) => new GrowthBook(new Context
    {
        ApiHost = apiHost,
        ClientKey = Key,
        DecryptionKey = DecryptionKey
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
    public void ItResolvesBothEndpoints()
    {
        using var growthBook = NewInstance();

        var info = growthBook.GetApiInfo();

        info.FeaturesUrl.Should().Be($"{Host}/api/features/{Key}");
        info.StreamUrl.Should().Be($"{Host}/sub/{Key}");
    }

    [Fact]
    public void ATrailingSlashOnTheHostDoesNotDoubleUpInTheUrl()
    {
        using var growthBook = NewInstance($"{Host}///");

        var info = growthBook.GetApiInfo();

        info.FeaturesUrl.Should().Be($"{Host}/api/features/{Key}",
            "the refresh worker trims the host the same way, and a report that disagrees with the real request is worse than none");
    }

    [Fact]
    public void TheIndividualAccessorsAgreeWithApiInfo()
    {
        using var growthBook = NewInstance();

        var info = growthBook.GetApiInfo();

        growthBook.GetApiHost().Should().Be(info.ApiHost);
        growthBook.GetClientKey().Should().Be(info.ClientKey);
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
    public void AnUnsetHostIsReportedWithoutThrowing()
    {
        using var growthBook = new GrowthBook(new Context { ClientKey = Key });

        var info = growthBook.GetApiInfo();

        info.ApiHost.Should().BeNull();
        info.FeaturesUrl.Should().Be($"/api/features/{Key}");
    }

    [Fact]
    public void NoValueCarriesTheDecryptionKey()
    {
        using var growthBook = NewInstance();

        var serialized = JsonConvert.SerializeObject(growthBook.GetApiInfo());

        serialized.Should().NotContain(DecryptionKey,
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
