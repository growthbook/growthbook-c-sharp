using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Api;
using GrowthBook.Api.Extensions;
using GrowthBook.Evaluation;
using GrowthBook.MultiUser;
using GrowthBook.MultiUser.Configuration;
using GrowthBook.Tests.StandardTests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace GrowthBook.Tests.CustomTests;

public class InterleaveTests
{
    private const string DecryptionKey = "MDEyMzQ1Njc4OWFiY2RlZg==";

    private const string Flag = @"{ ""$interleave:search"": { ""defaultValue"": ""popular"", ""rules"": [ {
        ""id"": ""$interleave:search"", ""force"": { ""interleave"": true }, ""coverage"": 1,
        ""hashAttribute"": ""id"", ""seed"": ""search-seed"", ""hashVersion"": 2 } ] } }";

    private const string Interleavings = @"{ ""search"": { ""trackingKey"": ""search-tk"", ""hashAttribute"": ""id"", ""seed"": ""search-seed"",
        ""variations"": [ { ""key"": ""popular"", ""config"": { ""list"": ""popular"" } }, { ""key"": ""buyers-pick"", ""config"": { ""list"": ""buyers"" } } ] } }";

    private const string Payload = @"{ ""features"": " + Flag + @", ""interleavings"": " + Interleavings + " }";

    private static readonly IDictionary<string, string[]> Lists = new Dictionary<string, string[]>
    {
        ["popular"] = new[] { "a", "b", "c", "d", "e" },
        ["buyers"] = new[] { "a", "x", "c", "y", "z" },
        ["fallback"] = new[] { "f1", "f2", "f3" }
    };

    private static readonly string[] DraftForR1 = { "a", "b", "x", "c", "d", "y", "e", "z" };

    public sealed class RankerConfig
    {
        public string List { get; set; }
    }

    private static InterleaveOptions<string, RankerConfig> SearchOptions() => new InterleaveOptions<string, RankerConfig>
    {
        Key = "search",
        RankingId = "r1",
        FallbackConfig = new RankerConfig { List = "fallback" },
        GetList = (config, cancellationToken) => Task.FromResult<IList<string>>(Lists[config.List].ToList())
    };

    [Fact]
    public async Task InterleavingsFetchedFromTheApiAreServedWithTheFeatures()
    {
        var exposures = new List<InterleaveExposure>();
        var cache = new InMemoryFeatureCache(60);
        var worker = new FeatureRefreshWorker(
            Substitute.For<ILogger<FeatureRefreshWorker>>(),
            new StubHttpClientFactory(Payload),
            new GrowthBookConfigurationOptions { PreferServerSentEvents = false },
            cache);
        var repository = new FeatureRepository(Substitute.For<ILogger<FeatureRepository>>(), cache, worker);

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = new JObject { ["id"] = "u1" },
            FeatureRepository = repository,
            InterleaveExposureCallback = exposures.Add
        });

        await growthBook.LoadFeatures();

        var result = await growthBook.InterleaveAsync(SearchOptions());

        result.InExperiment.Should().BeTrue("the definitions came in the same payload as the flag that turns them on");
        result.Result.Should().Equal(DraftForR1);
        exposures.Should().ContainSingle().Which.ExperimentId.Should().Be("search-tk");
    }

    [Fact]
    public async Task InterleavingsFetchedFromTheApiReachAMultiUserClient()
    {
        using var client = new GrowthBookClient(new Options
        {
            ClientKey = "sdk-test",
            HttpClientFactory = new StubHttpClientFactory(Payload),
            LoggerFactory = NullLoggerFactory.Instance
        });

        (await client.InitializeAsync()).Success.Should().BeTrue();

        var result = await client.InterleaveAsync(SearchOptions(), new UserContext { Attributes = new JObject { ["id"] = "u1" } });

        result.InExperiment.Should().BeTrue();
        result.Result.Should().Equal(DraftForR1);
    }

    [Fact]
    public void EncryptedInterleavingsAreDecrypted()
    {
        var parsed = Parse(@"{ ""features"": " + Flag + @", ""encryptedInterleavings"": """ + Encrypt(Interleavings) + @""" }");

        parsed.Interleavings["search"].TrackingKey.Should().Be("search-tk");
        parsed.Interleavings["search"].Variations.Select(x => x.Key).Should().Equal("popular", "buyers-pick");
    }

    [Fact]
    public void InterleavingsThatCannotBeDecryptedCostOnlyThemselves()
    {
        var parsed = Parse(@"{ ""features"": " + Flag + @", ""encryptedInterleavings"": ""not-encrypted"" }");

        parsed.Features.Should().ContainKey("$interleave:search");
        parsed.Interleavings.Should().BeNull();
    }

    /// <summary>
    /// Json.NET quotes the value it could not convert, or the path to where it stopped. Definitions can arrive
    /// encrypted, so neither may reach the log.
    /// </summary>
    [Theory]
    [InlineData(@"{ ""search"": { ""variations"": ""synthetic-secret"" } }")]
    [InlineData(@"{ ""synthetic-secret"": x }")]
    public void AnEncryptedDefinitionThatCannotBeReadDoesNotReachTheLog(string interleavings)
    {
        var logger = new CapturingLogger();

        Parse(@"{ ""features"": " + Flag + @", ""encryptedInterleavings"": """ + Encrypt(interleavings) + @""" }", logger).Features.Should().ContainKey("$interleave:search");

        logger.Warnings.Should().ContainSingle(message => message.Contains("Exception)")).Which.Should().NotContain("synthetic-secret");
    }

    [Fact]
    public void ARankerConfigThatDoesNotDecodeDoesNotReachTheLog()
    {
        var logger = new CapturingLogger();
        var parsed = Parse(Payload.Replace(@"""list"": ""popular""", @"""list"": ""synthetic-secret"""));

        global::GrowthBook.Utilities.InterleavingUtilities.GetRankers<Dictionary<string, int>>(new FeaturePayload(parsed.Features, null, parsed.Interleavings), logger).Should().BeEmpty();

        logger.Warnings.Should().ContainSingle().Which.Should().Contain("ranker 'popular' of interleaving 'search'").And.NotContain("synthetic-secret");
    }

    [Fact]
    public void ADefinitionThatDoesNotFitCostsOnlyItsOwnExperiment()
    {
        var parsed = Parse(@"{ ""features"": " + Flag + @", ""interleavings"": { ""search"": " + JObject.Parse(Interleavings)["search"] + @", ""misfit"": { ""variations"": 5 } } }");

        parsed.Features.Should().ContainKey("$interleave:search");
        parsed.Interleavings.Keys.Should().Equal("search");
    }

    [Fact]
    public void InterleavingsThatAreNotKeyedByExperimentAreIgnored()
    {
        var parsed = Parse(@"{ ""features"": " + Flag + @", ""interleavings"": [] }");

        parsed.Features.Should().ContainKey("$interleave:search");
        parsed.Interleavings.Should().BeNull();
    }

    [Fact]
    public async Task AFeaturesOnlyRefreshOfTheCacheDropsTheInterleavings()
    {
        var parsed = Parse(Payload);
        var cache = new InMemoryFeatureCache(60);

        await cache.RefreshWith(new FeaturePayload(parsed.Features, null, parsed.Interleavings));
        (await cache.GetPayload()).Interleavings.Should().ContainKey("search");

        await cache.RefreshWith(parsed.Features);

        (await cache.GetPayload()).Interleavings.Should().BeNull("they belong to the payload the features replaced");
    }

    [Fact]
    public async Task ACacheThatCannotStoreInterleavingsIsReportedOnce()
    {
        var logger = new CapturingLogger();
        var cache = Substitute.For<IGrowthBookFeatureCache>();

        cache.RefreshWith(Arg.Any<IDictionary<string, Feature>>(), Arg.Any<CancellationToken?>()).Returns(Task.CompletedTask);

        var worker = new FeatureRefreshWorker(logger, new StubHttpClientFactory(Payload), new GrowthBookConfigurationOptions { PreferServerSentEvents = false }, cache);

        await worker.RefreshCacheFromApi();
        await worker.RefreshCacheFromApi();

        logger.Warnings.Should().ContainSingle(message => message.Contains("interleavings"));
    }

    [Fact]
    public async Task InterleavingsOnTheContextAreServedWithItsFeatures()
    {
        var parsed = Parse(Payload);

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = new JObject { ["id"] = "u1" },
            Features = parsed.Features,
            Interleavings = parsed.Interleavings
        });

        (await growthBook.InterleaveAsync(SearchOptions())).Result.Should().Equal(DraftForR1);
    }

    [Fact]
    public async Task ReplacingTheFeaturesDropsTheInterleavingsThatCameWithThem()
    {
        var parsed = Parse(Payload);

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = new JObject { ["id"] = "u1" },
            Features = parsed.Features,
            Interleavings = parsed.Interleavings
        });

        growthBook.Features = parsed.Features;

        var result = await growthBook.InterleaveAsync(SearchOptions());

        result.Reason.Should().Be(InterleaveReason.NoExperiment);
        result.Result.Should().Equal(Lists["fallback"]);
    }

    [Fact]
    public async Task AGlobalAttributeOfTheClientIdentifiesTheUser()
    {
        using var client = await ClientFor(Payload, new Options { GlobalAttributes = new JObject { ["id"] = "u1" } });

        var result = await client.InterleaveAsync(SearchOptions(), new UserContext());

        result.InExperiment.Should().BeTrue("the evaluation hashes on the merged attributes, so the exposure has to as well");
    }

    [Fact]
    public void TheRankersAreTheActiveExperimentsWithTheirConfigsDecoded()
    {
        var payload = @"{ ""features"": { ""$interleave:search"": { ""defaultValue"": ""popular"" }, ""$interleave:three"": { ""defaultValue"": ""a"" } },
            ""interleavings"": { ""search"": " + JObject.Parse(Interleavings)["search"] + @",
                ""unflagged"": " + JObject.Parse(Interleavings)["search"] + @",
                ""three"": { ""variations"": [ { ""key"": ""a"" }, { ""key"": ""b"" }, { ""key"": ""c"" } ] } } }";

        using var growthBook = InstanceFor(payload);

        var rankers = growthBook.GetInterleaveRankers<RankerConfig>();

        rankers.Keys.Should().Equal("search");
        rankers["search"].Select(x => x.Key).Should().Equal("popular", "buyers-pick");
        rankers["search"].Select(x => x.Config.List).Should().Equal("popular", "buyers");
        growthBook.GetInterleaveRankersForKey<RankerConfig>("unflagged").Should().BeEmpty("its flag is not in the payload, so it is never interleaved");
        growthBook.GetInterleaveRankersForKey<RankerConfig>("missing").Should().BeEmpty();
    }

    [Fact]
    public void EveryCallDecodesTheRankersAnew()
    {
        using var growthBook = InstanceFor(Payload);

        growthBook.GetInterleaveRankersForKey<JObject>("search")[0].Config["list"] = "changed";

        ((string)growthBook.GetInterleaveRankersForKey<JObject>("search")[0].Config["list"]).Should().Be("popular");
    }

    [Fact]
    public async Task AConfigThatDoesNotDecodeIsReported()
    {
        using var client = await ClientFor(Payload);

        client.Invoking(x => x.GetInterleaveRankersForKey<int>("search")).Should().Throw<JsonException>();
        client.GetInterleaveRankers<int>().Should().BeEmpty();
    }

    [Fact]
    public async Task ASecondRankerWhoseConfigDoesNotDecodeServesTheFirst()
    {
        using var growthBook = InstanceFor(Payload.Replace(@"""config"": { ""list"": ""buyers"" }", @"""config"": [ 1 ]"));

        var result = await growthBook.InterleaveAsync(SearchOptions());

        result.Reason.Should().Be(InterleaveReason.InvalidConfig);
        result.Variation.Should().Be("popular");
        result.Result.Should().Equal(Lists["popular"]);
    }

    [Fact]
    public async Task AFirstRankerWhoseConfigDoesNotDecodeServesTheFallback()
    {
        using var growthBook = InstanceFor(Payload.Replace(@"""config"": { ""list"": ""popular"" }", @"""config"": [ 1 ]"));

        var result = await growthBook.InterleaveAsync(SearchOptions());

        result.Reason.Should().Be(InterleaveReason.InvalidConfig);
        result.Variation.Should().BeNull();
        result.Result.Should().Equal(Lists["fallback"]);
    }

    [Fact]
    public async Task BothRankersAreAskedAtOnce()
    {
        using var growthBook = InstanceFor(Payload);
        var treatmentAsked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var options = SearchOptions();
        options.GetList = async (config, cancellationToken) =>
        {
            if (config.List == "popular")
            {
                await treatmentAsked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            else
            {
                treatmentAsked.TrySetResult(true);
            }

            return Lists[config.List].ToList();
        };

        (await growthBook.InterleaveAsync(options)).InExperiment.Should().BeTrue();
    }

    [Fact]
    public async Task AFailedFirstRankerCancelsTheSecond()
    {
        using var growthBook = InstanceFor(Payload);
        var secondCancelled = false;

        var options = SearchOptions();
        options.GetList = async (config, cancellationToken) =>
        {
            if (config.List == "popular")
            {
                await Task.Yield();
                throw new InvalidOperationException("ranker down");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                secondCancelled = true;
                throw;
            }

            return Lists[config.List].ToList();
        };

        await growthBook.Awaiting(x => x.InterleaveAsync(options)).Should().ThrowAsync<InvalidOperationException>().WithMessage("ranker down");
        secondCancelled.Should().BeTrue("its list can no longer be used, so the work behind it should stop");
    }

    [Fact]
    public async Task AFailedFirstRankerReachesTheCallerOnlyOnceTheSecondHasReturned()
    {
        using var growthBook = InstanceFor(Payload);
        var secondReturned = false;

        var options = SearchOptions();
        options.GetList = async (config, cancellationToken) =>
        {
            if (config.List == "popular")
            {
                await Task.Yield();
                throw new InvalidOperationException("ranker down");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), CancellationToken.None);
            secondReturned = true;

            return Lists[config.List].ToList();
        };

        await growthBook.Awaiting(x => x.InterleaveAsync(options)).Should().ThrowAsync<InvalidOperationException>();
        secondReturned.Should().BeTrue("no call into the caller's ranking code is left running once the call has returned");
    }

    public static IEnumerable<object[]> ReasonCases() => new[]
    {
        new object[] { "no hash attribute", new JObject(), Payload, InterleaveReason.NoHashAttribute },
        new object[] { "targeting excludes the user", new JObject { ["id"] = "u1" }, Payload.Replace(@"""force""", @"""condition"": { ""country"": ""US"" }, ""force"""), InterleaveReason.NotTargeted },
        new object[] { "no hash attribute and excluded", new JObject(), Payload.Replace(@"""force""", @"""condition"": { ""country"": ""US"" }, ""force"""), InterleaveReason.NoHashAttribute },
        new object[] { "flag missing", new JObject { ["id"] = "u1" }, @"{ ""features"": {}, ""interleavings"": " + Interleavings + " }", InterleaveReason.NotTargeted },
        new object[] { "no experiment", new JObject { ["id"] = "u1" }, @"{ ""features"": " + Flag + " }", InterleaveReason.NoExperiment }
    };

    [Theory]
    [MemberData(nameof(ReasonCases))]
    public async Task TheReasonSaysWhyTheListWasNotInterleaved(string scenario, JObject attributes, string payload, InterleaveReason reason)
    {
        var parsed = Parse(payload);

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = attributes,
            Features = parsed.Features,
            Interleavings = parsed.Interleavings,
            LoggerFactory = NullLoggerFactory.Instance
        });

        var result = await growthBook.InterleaveAsync(SearchOptions());

        result.InExperiment.Should().BeFalse(scenario);
        result.Reason.Should().Be(reason, scenario);
    }

    [Fact]
    public async Task AnExposureCallbackThatThrowsDoesNotBreakServing()
    {
        var parsed = Parse(Payload);

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = new JObject { ["id"] = "u1" },
            Features = parsed.Features,
            Interleavings = parsed.Interleavings,
            InterleaveExposureCallback = _ => throw new InvalidOperationException("analytics down")
        });

        (await growthBook.InterleaveAsync(SearchOptions())).Result.Should().Equal(DraftForR1);
    }

    public sealed class Product
    {
        public int Id { get; set; }
    }

    public sealed class Unidentified
    {
        public string Name { get; set; }
    }

    [Fact]
    public async Task AnItemWithAnIdPropertyIsItsOwnId()
    {
        using var growthBook = InstanceFor(Payload);
        var products = new Dictionary<string, IList<Product>>
        {
            ["popular"] = new[] { new Product { Id = 1 }, new Product { Id = 2 } },
            ["buyers"] = new[] { new Product { Id = 2 }, new Product { Id = 3 } }
        };

        var result = await growthBook.InterleaveAsync(new InterleaveOptions<Product, RankerConfig>
        {
            Key = "search",
            RankingId = "r1",
            GetList = (config, cancellationToken) => Task.FromResult(products[config.List])
        });

        result.InExperiment.Should().BeTrue();
        result.Result.Select(x => x.Id).Should().BeEquivalentTo(new[] { 1, 2, 3 });
    }

    [Fact]
    public async Task AnItemWithoutAnIdServesTheFirstRanker()
    {
        using var growthBook = InstanceFor(Payload);

        var result = await growthBook.InterleaveAsync(new InterleaveOptions<Unidentified, RankerConfig>
        {
            Key = "search",
            RankingId = "r1",
            GetList = (config, cancellationToken) => Task.FromResult<IList<Unidentified>>(new[] { new Unidentified { Name = config.List } })
        });

        result.Reason.Should().Be(InterleaveReason.NoItemId);
        result.Result.Single().Name.Should().Be("popular");
    }

    [Fact]
    public async Task AMaxItemsOfZeroServesNothing()
    {
        using var growthBook = InstanceFor(Payload);
        var options = SearchOptions();
        options.MaxItems = 0;

        (await growthBook.InterleaveAsync(options)).Result.Should().BeEmpty();
    }

    [Fact]
    public async Task InvalidOptionsAreRejected()
    {
        using var growthBook = InstanceFor(Payload);
        var negative = SearchOptions();
        negative.MaxItems = -1;
        var noList = SearchOptions();
        noList.GetList = null;

        await growthBook.Awaiting(x => x.InterleaveAsync(negative)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await growthBook.Awaiting(x => x.InterleaveAsync(noList)).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task TheEventPropertiesNameTheExperimentOnlyWhenInterleaved()
    {
        using var growthBook = InstanceFor(Payload);
        var interleaved = await growthBook.InterleaveAsync(SearchOptions());
        var options = SearchOptions();
        options.Enabled = false;
        var served = await growthBook.InterleaveAsync(options);

        interleaved.GetEventProperties("b").Should().BeEquivalentTo(new Dictionary<string, object>
        {
            ["item_id"] = "b",
            ["experiment_id"] = "search-tk",
            ["ranking_id"] = "r1"
        });
        served.GetEventProperties("b").Should().BeEquivalentTo(new Dictionary<string, object> { ["item_id"] = "b" });
    }

    [Fact]
    public async Task ARankingIdIsGeneratedWhenNoneIsGiven()
    {
        using var growthBook = InstanceFor(Payload);
        var options = SearchOptions();
        options.RankingId = null;

        var result = await growthBook.InterleaveAsync(options);

        Guid.TryParse(result.RankingId, out _).Should().BeTrue();
        result.TrackingProps.RankingId.Should().Be(result.RankingId);
    }

    [Fact]
    public async Task InterleavingsAnsweredByARemoteEvaluationAreServed()
    {
        var remoteResponse = @"{ ""features"": { ""$interleave:search"": { ""defaultValue"": { ""interleave"": true } } }, ""interleavings"": " + Interleavings + " }";
        var httpClientFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        httpClientFactory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new FixedResponseHandler(remoteResponse)));

        var repository = new FeatureRepository(
            Substitute.For<ILogger<FeatureRepository>>(),
            new InMemoryFeatureCache(60),
            Substitute.For<IGrowthBookFeatureRefreshWorker>(),
            new RemoteEvaluationService(Substitute.For<ILogger<RemoteEvaluationService>>(), httpClientFactory));

        using var growthBook = new GrowthBook(new Context
        {
            ApiHost = "https://api.example.com",
            ClientKey = "sdk-test",
            RemoteEval = true,
            Attributes = new JObject { ["id"] = "u1" },
            FeatureRepository = repository,
            LoggerFactory = NullLoggerFactory.Instance
        });

        await growthBook.LoadFeatures();

        var result = await growthBook.InterleaveAsync(SearchOptions());

        result.InExperiment.Should().BeTrue("the response carried the definitions beside the flag it evaluated, as the JavaScript SDK reads it");
        result.Result.Should().Equal(DraftForR1);
    }

    [Fact]
    public async Task InterleavingsOnTheContextAreServedWithItsEncryptedFeatures()
    {
        var parsed = Parse(Payload);

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = new JObject { ["id"] = "u1" },
            EncryptedFeatures = Encrypt(Flag),
            DecryptionKey = DecryptionKey,
            Interleavings = parsed.Interleavings,
            LoggerFactory = NullLoggerFactory.Instance
        });

        (await growthBook.InterleaveAsync(SearchOptions())).Result.Should().Equal(DraftForR1);
    }

    [Fact]
    public void APayloadCanBeStoredAsJsonAndReadBack()
    {
        var parsed = Parse(Payload);
        var json = JsonConvert.SerializeObject(new FeaturePayload(parsed.Features, null, parsed.Interleavings));

        var read = JsonConvert.DeserializeObject<FeaturePayload>(json);

        read.Features.Should().ContainKey("$interleave:search");
        read.Interleavings["search"].TrackingKey.Should().Be("search-tk",
            "a cache shared between processes stores the payload in some serialized form");
    }

    public class Listing
    {
        public string Id { get; set; }
        public string ID { get; set; }
    }

    public sealed class FeaturedListing : Listing
    {
        public new string Id { get; set; }
    }

    [Fact]
    public async Task AnIdNamedInMoreThanOneWayIsReadFromTheExactName()
    {
        using var growthBook = InstanceFor(Payload);
        var listings = new Dictionary<string, IList<FeaturedListing>>
        {
            ["popular"] = new[] { new FeaturedListing { Id = "a" }, new FeaturedListing { Id = "b" } },
            ["buyers"] = new[] { new FeaturedListing { Id = "b" }, new FeaturedListing { Id = "c" } }
        };

        var result = await growthBook.InterleaveAsync(new InterleaveOptions<FeaturedListing, RankerConfig>
        {
            Key = "search",
            RankingId = "r1",
            GetList = (config, cancellationToken) => Task.FromResult(listings[config.List])
        });

        result.InExperiment.Should().BeTrue();
        result.Result.Select(x => x.Id).Should().BeEquivalentTo(new[] { "a", "b", "c" });
    }

    [Fact]
    public async Task AFractionalNumberIsItsOwnId()
    {
        using var growthBook = InstanceFor(Payload);
        var numbers = new Dictionary<string, IList<double>>
        {
            ["popular"] = new[] { 1.5, 2.5 },
            ["buyers"] = new[] { 2.5, 3.5 }
        };

        var result = await growthBook.InterleaveAsync(new InterleaveOptions<double, RankerConfig>
        {
            Key = "search",
            RankingId = "r1",
            GetList = (config, cancellationToken) => Task.FromResult(numbers[config.List])
        });

        result.InExperiment.Should().BeTrue("JavaScript reads any number as its own id");
        result.Result.Should().BeEquivalentTo(new[] { 1.5, 2.5, 3.5 });
    }

    [Fact]
    public async Task JsonIdsBeyondDoublePrecisionStayDistinct()
    {
        using var growthBook = InstanceFor(Payload);
        var lists = new Dictionary<string, IList<JToken>>
        {
            ["popular"] = JArray.Parse(@"[ { ""id"": 9007199254740992 }, { ""id"": 9007199254740993 } ]").ToList(),
            ["buyers"] = JArray.Parse(@"[ { ""id"": 9007199254740993 }, { ""id"": 9007199254740994 } ]").ToList()
        };

        var result = await growthBook.InterleaveAsync(new InterleaveOptions<JToken, RankerConfig>
        {
            Key = "search",
            RankingId = "r1",
            GetList = (config, cancellationToken) => Task.FromResult(lists[config.List])
        });

        result.InExperiment.Should().BeTrue();
        result.Result.Select(x => (long)x["id"]).Should().BeEquivalentTo(new[] { 9007199254740992L, 9007199254740993L, 9007199254740994L },
            "each id is a different product, which reading them as doubles would merge");
    }

    [Theory]
    [InlineData("9007199254740992", "9007199254740992")]
    [InlineData("9007199254740993", "9007199254740993")]
    [InlineData("-9007199254740993.10", "-9007199254740993.1")]
    [InlineData("1.0000000000000000000000000001", "1.0000000000000000000000000001")]
    [InlineData("79228162514264337593543950335", "79228162514264337593543950335")]
    [InlineData("2.00", "2")]
    [InlineData("0.00", "0")]
    [InlineData("0.1", "0.1")]
    [InlineData("0.0000001", "1e-7")]
    public void ADecimalIdKeepsItsExactValue(string number, string id)
    {
        var value = decimal.Parse(number, System.Globalization.CultureInfo.InvariantCulture);

        global::GrowthBook.Utilities.Interleaver.DefaultItemId<decimal>()(value).Should().Be(id);
        global::GrowthBook.Utilities.Interleaver.DefaultItemId<object>()(new { Id = value }).Should().Be(id);
        global::GrowthBook.Utilities.Interleaver.DefaultItemId<JToken>()(new JObject { ["id"] = value }).Should().Be(id);
    }

    [Theory]
    [InlineData(0.1f, "0.1")]
    [InlineData(16777216f, "16777216")]
    [InlineData(1e-7f, "1e-7")]
    [InlineData(float.NaN, null)]
    public void AFloatIdKeepsItsOwnDigits(float value, string id)
    {
        global::GrowthBook.Utilities.Interleaver.DefaultItemId<float>()(value).Should().Be(id);
        global::GrowthBook.Utilities.Interleaver.DefaultItemId<object>()(new { Id = value }).Should().Be(id);
        global::GrowthBook.Utilities.Interleaver.DefaultItemId<JToken>()(new JObject { ["id"] = value }).Should().Be(id);
    }

    [Fact]
    public async Task DecimalIdsBeyondDoublePrecisionStayDistinct()
    {
        using var growthBook = InstanceFor(Payload);
        var numbers = new Dictionary<string, IList<decimal>>
        {
            ["popular"] = new[] { 9007199254740992m, 9007199254740993m },
            ["buyers"] = new[] { 9007199254740993m, 9007199254740994m }
        };

        var result = await growthBook.InterleaveAsync(new InterleaveOptions<decimal, RankerConfig>
        {
            Key = "search",
            RankingId = "r1",
            GetList = (config, cancellationToken) => Task.FromResult(numbers[config.List])
        });

        result.InExperiment.Should().BeTrue();
        result.Result.Should().BeEquivalentTo(new[] { 9007199254740992m, 9007199254740993m, 9007199254740994m });
    }

    [Theory]
    [InlineData(@"{ ""id"": [ 1, 2 ] }", "1,2")]
    [InlineData(@"{ ""id"": { ""sku"": 1 } }", "[object Object]")]
    [InlineData(@"{ ""id"": 1.5 }", "1.5")]
    [InlineData(@"{ ""id"": ""a"" }", "a")]
    public void AJsonIdIsWrittenAsJavaScriptWritesIt(string item, string id)
    {
        global::GrowthBook.Utilities.Interleaver.DefaultItemId<JToken>()(JToken.Parse(item)).Should().Be(id);
    }

    public enum Shelf
    {
        Top = 2
    }

    [Fact]
    public void AnEnumValueIsReadAsItsNumber()
    {
        global::GrowthBook.Utilities.Interleaver.DefaultItemId<JToken>()(new JValue(Shelf.Top)).Should().Be("2");
    }

    [Fact]
    public async Task UnrecordedExposuresAreReportedOnce()
    {
        var provider = new CapturingProvider();
        var parsed = Parse(Payload);

        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(provider));
        using var growthBook = new GrowthBook(new Context
        {
            Attributes = new JObject { ["id"] = "u1" },
            Features = parsed.Features,
            Interleavings = parsed.Interleavings,
            LoggerFactory = loggerFactory
        });

        await growthBook.InterleaveAsync(SearchOptions());
        await growthBook.InterleaveAsync(SearchOptions());

        provider.Warnings.Should().ContainSingle(message => message.Contains("InterleaveExposureCallback"));
    }

    private sealed class CapturingProvider : ILoggerProvider, ILogger
    {
        public List<string> Warnings { get; } = new List<string>();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                lock (Warnings)
                {
                    Warnings.Add(formatter(state, exception));
                }
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class FixedResponseHandler : HttpMessageHandler
    {
        private readonly string _body;

        public FixedResponseHandler(string body) => _body = body;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_body, Encoding.UTF8, "application/json") });
    }

    private static GrowthBook InstanceFor(string payload)
    {
        var parsed = Parse(payload);

        return new GrowthBook(new Context
        {
            Attributes = new JObject { ["id"] = "u1" },
            Features = parsed.Features,
            Interleavings = parsed.Interleavings,
            LoggerFactory = NullLoggerFactory.Instance
        });
    }

    private static async Task<GrowthBookClient> ClientFor(string payload, Options options = null)
    {
        var parsed = Parse(payload);

        options ??= new Options();
        options.LoggerFactory = NullLoggerFactory.Instance;
        options.FeatureRepository = new InterleaveCasesTests.PayloadRepository(new FeaturePayload(parsed.Features, null, parsed.Interleavings));

        var client = new GrowthBookClient(options);

        await client.InitializeAsync();

        return client;
    }

    private static HttpClientExtensions.ParsedPayload Parse(string json, ILogger logger = null) =>
        HttpClientExtensions.ParsePayloadFrom(json, logger ?? NullLogger<FeatureRefreshWorker>.Instance,
            new GrowthBookConfigurationOptions { DecryptionKey = DecryptionKey });

    private static string Encrypt(string plaintext)
    {
        using var aes = Aes.Create();

        aes.Key = Convert.FromBase64String(DecryptionKey);
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.GenerateIV();

        using var encryptor = aes.CreateEncryptor();

        var bytes = Encoding.UTF8.GetBytes(plaintext);

        return $"{Convert.ToBase64String(aes.IV)}.{Convert.ToBase64String(encryptor.TransformFinalBlock(bytes, 0, bytes.Length))}";
    }

    private sealed class CapturingLogger : ILogger<FeatureRefreshWorker>
    {
        public List<string> Warnings { get; } = new List<string>();

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception) + exception);
            }
        }
    }

    private sealed class StubHttpClientFactory : HttpClientFactory
    {
        private readonly string _payloadJson;

        public StubHttpClientFactory(string payloadJson) => _payloadJson = payloadJson;

        protected internal override HttpClient CreateClient(Func<HttpClient, HttpClient> configure) =>
            configure(new HttpClient(new StubHandler(_payloadJson)));

        private sealed class StubHandler : HttpMessageHandler
        {
            private readonly string _payloadJson;

            public StubHandler(string payloadJson) => _payloadJson = payloadJson;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(_payloadJson, Encoding.UTF8, "application/json")
                });
        }
    }
}
