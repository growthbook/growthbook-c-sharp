using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Api;
using GrowthBook.Exceptions;
using GrowthBook.Services;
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

    private const string ForStaff = @"""features"": { ""for-staff"": { ""defaultValue"": false, ""rules"": [
        { ""condition"": { ""id"": { ""$inGroup"": ""staff"" } }, ""force"": true } ] } }";

    private const string PayloadWithGroups = "{" + ForStaff + @", ""savedGroups"": { ""staff"": [ ""user-1"" ] } }";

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
        var context = NewContext(Payload);
        context.FeatureRepository = Substitute.For<IGrowthBookFeatureRepository>();

        using var growthBook = new GrowthBook(context);

        growthBook.IsOn("new-home").Should().BeTrue("the snapshot is the whole point of bootstrapping");
        context.FeatureRepository.DidNotReceiveWithAnyArgs().GetFeatures(default, default);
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
        using var growthBook = new GrowthBook(NewContext(PayloadWithGroups));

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
    public void EncryptedSavedGroupsAreDecryptedWithTheKey()
    {
        var groups = Encrypt(@"{ ""staff"": [ ""user-1"" ] }");
        var context = NewContext($@"{{ {ForStaff}, ""encryptedSavedGroups"": ""{groups}"" }}");
        context.DecryptionKey = DecryptionKey;

        using var growthBook = new GrowthBook(context);

        growthBook.IsOn("for-staff").Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATimestampValueKeepsItsText(bool encrypted)
    {
        const string features = @"{ ""starts"": { ""defaultValue"": ""2026-01-02T03:04:05.000+02:00"" } }";

        var context = NewContext(encrypted
            ? $@"{{ ""encryptedFeatures"": ""{Encrypt(features)}"" }}"
            : $@"{{ ""features"": {features} }}");
        context.DecryptionKey = DecryptionKey;

        using var growthBook = new GrowthBook(context);

        growthBook.EvalFeature("starts").Value.ToString().Should().Be("2026-01-02T03:04:05.000+02:00", "a fetched payload is read the same way");
    }

    [Theory]
    [InlineData(@"{ ""features"": ")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(@"[]")]
    [InlineData(@"{ ""features"": { ""a"": { ""rules"": [ { ""namespace"": [ ""n"" ] } ] } } }")]
    [InlineData(@"null")]
    [InlineData(@"{}")]
    [InlineData(@"{ ""status"": 400, ""error"": ""Invalid API key"" }")]
    public void APayloadThatCarriesNothingUsableFailsAtStartup(string payload)
    {
        Action construct = () => new GrowthBook(NewContext(payload));

        construct.Should().Throw<ArgumentException>().WithMessage("InitialPayload *");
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
    public void ThePayloadTakesPrecedenceOverTheContext()
    {
        var context = NewContext(PayloadWithGroups);
        context.Features = new Dictionary<string, Feature> { ["from-context"] = new Feature { DefaultValue = true } };
        context.EncryptedFeatures = "not even readable";
        context.SavedGroups = JObject.Parse(@"{ ""staff"": [ ""user-2"" ] }");

        using var growthBook = new GrowthBook(context);

        growthBook.Features.Keys.Should().Equal("for-staff");
        growthBook.IsOn("for-staff").Should().BeTrue("the JavaScript SDK assigns the payload over the options");
    }

    [Fact]
    public void WhatThePayloadLeavesOutComesFromTheContext()
    {
        var features = NewContext(@"{ ""savedGroups"": { ""staff"": [ ""user-1"" ] } }");
        features.Features = new Dictionary<string, Feature>(JObject.Parse("{" + ForStaff + "}")["features"].ToObject<Dictionary<string, Feature>>());
        var groups = NewContext("{" + ForStaff + "}");
        groups.SavedGroups = JObject.Parse(@"{ ""staff"": [ ""user-1"" ] }");

        using var withContextFeatures = new GrowthBook(features);
        using var withContextGroups = new GrowthBook(groups);

        withContextFeatures.IsOn("for-staff").Should().BeTrue();
        withContextGroups.IsOn("for-staff").Should().BeTrue();
    }

    [Fact]
    public void StickyBucketsAreLoadedForTheAttributesThePayloadBucketsOn()
    {
        var service = Substitute.For<IStickyBucketService>();
        var context = NewContext(@"{ ""features"": { ""test"": { ""rules"": [
            { ""key"": ""exp"", ""variations"": [ 0, 1 ], ""hashAttribute"": ""deviceId"" } ] } } }");
        context.Attributes = new JObject { ["id"] = "user-1", ["deviceId"] = "device-1" };
        context.StickyBucketService = service;

        using var growthBook = new GrowthBook(context);

        service.Received().GetAllAssignments(Arg.Is<IEnumerable<string>>(x => x.Contains("deviceId||device-1")));
    }

    [Fact]
    public async Task WithNowhereToFetchFromTheAsyncMethodsReadThePayload()
    {
        using var growthBook = new GrowthBook(NewContext(Payload));

        (await growthBook.IsOnAsync("new-home")).Should().BeTrue();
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

    private static string Encrypt(string plaintext)
    {
        using var aes = Aes.Create();

        aes.Key = Convert.FromBase64String(DecryptionKey);

        using var encryptor = aes.CreateEncryptor();

        var bytes = Encoding.UTF8.GetBytes(plaintext);

        return $"{Convert.ToBase64String(aes.IV)}.{Convert.ToBase64String(encryptor.TransformFinalBlock(bytes, 0, bytes.Length))}";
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
