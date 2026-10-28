using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Api;
using GrowthBook.Exceptions;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace GrowthBook.Tests.CustomTests;

/// <summary>
/// Covers starting from a payload that was handed to the SDK rather than fetched. A service that boots while
/// the API is unreachable would otherwise evaluate every feature as missing until the first successful refresh.
/// </summary>
public class InlinePayloadBootstrapTests : UnitTest
{
    private const string Payload = @"{ ""features"": { ""new-home"": { ""defaultValue"": true } } }";

    // Taken from the shared decrypt cases, so the fixture is the reference SDK's own.
    private const string EncryptedFeatures = "m5ylFM6ndyOJA2OPadubkw==.Uu7ViqgKEt/dWvCyhI46q088PkAEJbnXKf3KPZjf9IEQQ+A8fojNoxw4wIbPX3aj";
    private const string DecryptionKey = "Zvwv/+uhpFDznZ6SX28Yjg==";

    private static Context NewContext(string payload) => new Context
    {
        Attributes = JObject.FromObject(new { id = "user-1" }),
        InitialPayload = payload
    };

    [Fact]
    public void AFeatureFromThePayloadEvaluatesWithoutAnyFetch()
    {
        using var growthBook = new GrowthBook(NewContext(Payload));

        growthBook.IsOn("new-home").Should().BeTrue("the snapshot is the whole point of bootstrapping");
    }

    [Fact]
    public void EvalFeatureReadsThePayloadToo()
    {
        using var growthBook = new GrowthBook(NewContext(Payload));

        growthBook.EvalFeature("new-home").Source.Should().Be(FeatureResult.SourceId.DefaultValue);
    }

    [Fact]
    public void SavedGroupsArriveWithThePayload()
    {
        const string payloadWithGroups = @"{
            ""features"": { ""for-staff"": { ""defaultValue"": false, ""rules"": [
                { ""condition"": { ""id"": { ""$inGroup"": ""staff"" } }, ""force"": true } ] } },
            ""savedGroups"": { ""staff"": [ ""user-1"" ] }
        }";

        using var growthBook = new GrowthBook(NewContext(payloadWithGroups));

        growthBook.IsOn("for-staff").Should().BeTrue("a rule cannot resolve a saved group the payload failed to carry");
    }

    [Fact]
    public void AnEncryptedPayloadIsDecryptedWithTheKey()
    {
        var context = NewContext($@"{{ ""encryptedFeatures"": ""{EncryptedFeatures}"" }}");
        context.DecryptionKey = DecryptionKey;

        using var growthBook = new GrowthBook(context);

        growthBook.IsOn("feature").Should().BeTrue();
    }

    [Fact]
    public void TheLongStandingEncryptedFeaturesPropertyWorksAsABootstrapToo()
    {
        var context = new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            EncryptedFeatures = EncryptedFeatures,
            DecryptionKey = DecryptionKey
        };

        using var growthBook = new GrowthBook(context);

        growthBook.IsOn("feature").Should().BeTrue(
            "the property documented decryption but nothing in the core ever read it");
    }

    [Fact]
    public void MalformedJsonFailsAtStartup()
    {
        Action construct = () => new GrowthBook(NewContext(@"{ ""features"": "));

        construct.Should().Throw<ArgumentException>()
            .Which.ParamName.Should().Be(nameof(Context.InitialPayload));
    }

    [Fact]
    public void AnUndecryptablePayloadFailsAtStartup()
    {
        var context = NewContext($@"{{ ""encryptedFeatures"": ""{EncryptedFeatures}"" }}");
        context.DecryptionKey = "Zvwv/+uhpFDznZ6SX39Yjg==";

        Action construct = () => new GrowthBook(context);

        // A wrong key does not fail the cipher, it produces garbage, so the error has to name the likely cause.
        construct.Should().Throw<DecryptionException>()
            .WithMessage("*DecryptionKey does not match*", "a silent empty start is what this option exists to prevent");
    }

    [Fact]
    public void AnEncryptedPayloadWithNoKeyFailsAtStartup()
    {
        Action construct = () => new GrowthBook(NewContext($@"{{ ""encryptedFeatures"": ""{EncryptedFeatures}"" }}"));

        construct.Should().Throw<ArgumentException>().WithMessage("*DecryptionKey*");
    }

    [Fact]
    public void FeaturesSetDirectlyOnTheContextWin()
    {
        var context = NewContext(Payload);
        context.Features = new Dictionary<string, Feature> { ["new-home"] = new Feature { DefaultValue = false } };

        using var growthBook = new GrowthBook(context);

        growthBook.IsOn("new-home").Should().BeFalse("the payload only fills a gap, it does not overrule an explicit setting");
    }

    [Fact]
    public async Task ASuccessfulRefreshReplacesThePayload()
    {
        var context = NewContext(Payload);
        context.FeatureRepository = RepositoryReturning(new Dictionary<string, Feature>
        {
            ["new-home"] = new Feature { DefaultValue = false }
        });

        using var growthBook = new GrowthBook(context);

        growthBook.IsOn("new-home").Should().BeTrue();

        await growthBook.LoadFeatures();

        growthBook.IsOn("new-home").Should().BeFalse("the payload is a bridge until the server answers");
    }

    [Fact]
    public async Task AFailedRefreshLeavesThePayloadInPlace()
    {
        var context = NewContext(Payload);
        context.FeatureRepository = RepositoryThrowing(new FeatureLoadException("the API is unreachable"));

        using var growthBook = new GrowthBook(context);

        var result = await growthBook.LoadFeaturesWithResult();

        result.Success.Should().BeFalse("the caller still has to see that the network failed");
        growthBook.IsOn("new-home").Should().BeTrue("evaluation keeps working from the snapshot");
    }

    [Fact]
    public void ACloneKeepsThePayload()
    {
        NewContext(Payload).Clone().InitialPayload.Should().Be(Payload);
    }

    [Fact]
    public void NoPayloadStillStartsEmpty()
    {
        using var growthBook = new GrowthBook(new Context { Attributes = JObject.FromObject(new { id = "user-1" }) });

        growthBook.IsOn("new-home").Should().BeFalse();
    }

    private static IGrowthBookFeatureRepository RepositoryReturning(IDictionary<string, Feature> features)
    {
        var repository = Substitute.For<IGrowthBookFeatureRepository>();

        repository.GetFeatures(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult(features));

        return repository;
    }

    private static IGrowthBookFeatureRepository RepositoryThrowing(Exception exception)
    {
        var repository = Substitute.For<IGrowthBookFeatureRepository>();

        repository.GetFeatures(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns<Task<IDictionary<string, Feature>>>(_ => throw exception);

        return repository;
    }
}
