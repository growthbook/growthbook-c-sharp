using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Api;
using GrowthBook.Evaluation;
using GrowthBook.MultiUser;
using GrowthBook.MultiUser.Configuration;
using GrowthBook.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace GrowthBook.Tests.ApiTests;

/// <summary>
/// Covers the route a contextual bandit definition travels: out of the feature payload, through the refresh worker
/// and repository, and into the evaluation that buckets against its weights.
/// </summary>
public class ContextualBanditPayloadTests
{
    private const string PayloadWithBandits = @"{
        ""features"": { ""bandit-feature"": { ""defaultValue"": ""default"", ""rules"": [ {
            ""key"": ""bandit-exp"", ""seed"": ""bandit-exp"", ""hashAttribute"": ""id"", ""hashVersion"": 2,
            ""coverage"": 1, ""contextualVariations"": [ ""control"", ""treatment"" ],
            ""weights"": [ 0.5, 0.5 ], ""meta"": [ { ""key"": ""0"" }, { ""key"": ""1"" } ],
            ""contextualBanditRef"": ""cb-bandit"" } ] } },
        ""contextualBandits"": { ""cb-bandit"": { ""banditVersion"": 7,
            ""contexts"": [ { ""leafId"": 1, ""condition"": {}, ""weights"": [ 1, 0 ] } ] } }
    }";

    private const string PayloadWithARemoteGroupLeaf = @"{
        ""features"": { ""bandit-feature"": { ""defaultValue"": ""default"", ""rules"": [ {
            ""key"": ""bandit-exp"", ""seed"": ""bandit-exp"", ""hashAttribute"": ""id"", ""hashVersion"": 2,
            ""coverage"": 1, ""contextualVariations"": [ ""control"", ""treatment"" ],
            ""weights"": [ 0.5, 0.5 ], ""meta"": [ { ""key"": ""0"" }, { ""key"": ""1"" } ],
            ""contextualBanditRef"": ""cb-bandit"" } ] } },
        ""contextualBandits"": { ""cb-bandit"": { ""banditVersion"": 7, ""contexts"": [
            { ""leafId"": 1, ""condition"": { ""$savedGroup"": { ""id"": ""grp_vip"" } }, ""weights"": [ 0, 1 ] },
            { ""leafId"": 2, ""condition"": {}, ""weights"": [ 1, 0 ] } ] } }
    }";

    private static readonly JObject RemoteVipGroup = JObject.Parse(@"{
        ""grp_vip"": { ""type"": ""remote"", ""attributeKey"": ""account_id"" }
    }");

    [Fact]
    public void ALeafConditionSeesTheInstancesRemoteGroupIds()
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithARemoteGroupLeaf);

        GrowthBook Create(IList<string> remoteGroupIds) => new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "1", account_id = "a1" }),
            Features = payload.Features,
            ContextualBandits = payload.ContextualBandits,
            SavedGroups = RemoteVipGroup,
            RemoteGroupIds = remoteGroupIds,
            LoggerFactory = NullLoggerFactory.Instance
        });

        using var member = Create(new List<string> { "grp_vip" });
        using var other = Create(new List<string>());

        var memberResult = member.EvalFeature("bandit-feature");
        memberResult.ExperimentResult.LeafId.Should().Be(1);
        memberResult.Value.ToString().Should().Be("treatment");
        other.EvalFeature("bandit-feature").ExperimentResult.LeafId.Should().Be(2);
    }

    [Fact]
    public async Task ALeafConditionSeesEachClientUsersRemoteGroupIds()
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithARemoteGroupLeaf);
        var repository = Substitute.For<IGrowthBookFeatureRepository>();
        repository.GetFeatures(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult(payload.Features));

        using var client = new GrowthBookClient(new Options
        {
            ClientKey = "sdk-test",
            FeatureRepository = repository,
            ContextualBandits = payload.ContextualBandits,
            SavedGroups = RemoteVipGroup,
            LoggerFactory = NullLoggerFactory.Instance
        });
        await client.InitializeAsync();

        var attributes = JObject.FromObject(new { id = "1", account_id = "a1" });

        client.EvalFeature("bandit-feature", new UserContext { Attributes = attributes, RemoteGroupIds = new List<string> { "grp_vip" } })
            .ExperimentResult.LeafId.Should().Be(1);
        client.EvalFeature("bandit-feature", new UserContext { Attributes = attributes, RemoteGroupIds = new List<string>() })
            .ExperimentResult.LeafId.Should().Be(2);
    }

    [Fact]
    public async Task RefreshCacheFromApi_ShouldExposeTheContextualBanditsFromThePayload()
    {
        var cache = new InMemoryFeatureCache(60);
        var worker = CreateWorker(PayloadWithBandits, cache);

        await worker.RefreshCacheFromApi();

        var bandits = (await cache.GetPayload()).ContextualBandits;

        bandits.Should().ContainKey("cb-bandit");
        bandits["cb-bandit"].BanditVersion.Should().Be(7);
        bandits["cb-bandit"].Contexts.Should().HaveCount(1);
        bandits["cb-bandit"].Contexts[0].Weights.Should().BeEquivalentTo(new[] { 1d, 0d });
    }

    [Fact]
    public async Task RefreshCacheFromApi_WithUndecryptableBandits_ShouldStillDeliverTheFeatures()
    {
        const string payload = @"{ ""features"": { ""a"": { ""defaultValue"": true } },
                                   ""encryptedContextualBandits"": ""not-actually-encrypted"" }";

        var cache = new InMemoryFeatureCache(60);
        var worker = CreateWorker(payload, cache);

        var features = await worker.RefreshCacheFromApi();

        // Losing the bandits must not cost the caller their features: every rule referencing one just falls back to
        // its own marginal weights.
        features.Should().ContainKey("a");
        (await cache.GetPayload()).ContextualBandits.Should().BeNull();
    }

    /// <summary>
    /// The same rule, but carrying explicit ranges as well. The ranges put every user in the second variation,
    /// the leaf's weights allow only the first, so whichever of the two actually decides is visible in the value.
    /// </summary>
    private const string PayloadWithBanditAndRanges = @"{
        ""features"": { ""bandit-feature"": { ""defaultValue"": ""default"", ""rules"": [ {
            ""key"": ""bandit-exp"", ""seed"": ""bandit-exp"", ""hashAttribute"": ""id"", ""hashVersion"": 2,
            ""coverage"": 1, ""contextualVariations"": [ ""control"", ""treatment"" ],
            ""weights"": [ 0.5, 0.5 ], ""ranges"": [ [ 0, 0 ], [ 0, 1 ] ],
            ""meta"": [ { ""key"": ""0"" }, { ""key"": ""1"" } ],
            ""contextualBanditRef"": ""cb-bandit"" } ] } },
        ""contextualBandits"": { ""cb-bandit"": { ""banditVersion"": 7,
            ""contexts"": [ { ""leafId"": 1, ""condition"": {}, ""weights"": [ 1, 0 ] } ] } }
    }";

    [Fact]
    public async Task TheLeafsWeightsDecideTheAssignmentEvenWhenTheRuleCarriesRanges()
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithBanditAndRanges);
        var repository = Substitute.For<IGrowthBookFeatureRepository, IGrowthBookContextualBanditSource>();

        repository.GetFeatures(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult(payload.Features));
        ((IGrowthBookContextualBanditSource)repository)
            .GetPayload(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult(new FeaturePayload(payload.Features, payload.ContextualBandits)));

        using var growthBook = new GrowthBook(new Context(new { id = "1" }) { FeatureRepository = repository });

        await growthBook.LoadFeatures();

        var result = growthBook.EvalFeature("bandit-feature");

        result.Value.ToString().Should().Be("control",
            "the leaf's weights allow only the first variation, so ranges left over from the rule must not be the ones that select it");
        result.ExperimentResult.VariationWeights.Should().BeEquivalentTo(new[] { 1d, 0d },
            "tracking has to report the weights that actually produced the assignment");
    }

    /// <summary>
    /// The ranges put every user in the second variation, the rule's weights allow only the first. Without a matching
    /// leaf the weights decide; without the definition the rule is an ordinary experiment and its ranges do.
    /// </summary>
    [Theory]
    [InlineData("cb-bandit", "control")]
    [InlineData("cb-missing", "treatment")]
    public void TheRulesRangesDecideTheAssignmentOnlyWhenTheBanditIsMissing(string banditKey, string expectedValue)
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(@"{
            ""features"": { ""bandit-feature"": { ""defaultValue"": ""default"", ""rules"": [ {
                ""key"": ""bandit-exp"", ""seed"": ""bandit-exp"", ""hashAttribute"": ""id"", ""hashVersion"": 2,
                ""coverage"": 1, ""contextualVariations"": [ ""control"", ""treatment"" ],
                ""weights"": [ 1, 0 ], ""ranges"": [ [ 0, 0 ], [ 0, 1 ] ],
                ""meta"": [ { ""key"": ""0"" }, { ""key"": ""1"" } ],
                ""contextualBanditRef"": """ + banditKey + @""" } ] } },
            ""contextualBandits"": { ""cb-bandit"": { ""banditVersion"": 7,
                ""contexts"": [ { ""leafId"": 1, ""condition"": { ""country"": ""US"" }, ""weights"": [ 0, 1 ] } ] } }
        }");

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "1", country = "UA" }),
            Features = payload.Features,
            ContextualBandits = payload.ContextualBandits,
            LoggerFactory = NullLoggerFactory.Instance
        });

        var result = growthBook.EvalFeature("bandit-feature");

        result.Value.ToString().Should().Be(expectedValue);

        if (banditKey == "cb-bandit")
        {
            result.ExperimentResult.LeafId.Should().Be(ContextualBandit.FallbackLeafId);
            result.ExperimentResult.VariationWeights.Should().Equal(1d, 0d);
        }
        else
        {
            result.ExperimentResult.LeafId.Should().BeNull();
        }
    }

    /// <summary>
    /// A variation restored from a sticky bucket was chosen by whatever leaf applied at the time, which is not
    /// recorded anywhere. Reporting the leaf selected now would claim weights of [1, 0] produced a treatment.
    /// </summary>
    [Fact]
    public async Task AReusedStickyAssignmentCarriesNoBanditDetails()
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithBandits);
        var repository = Substitute.For<IGrowthBookFeatureRepository, IGrowthBookContextualBanditSource>();

        repository.GetFeatures(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult(payload.Features));
        ((IGrowthBookContextualBanditSource)repository)
            .GetPayload(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult(new FeaturePayload(payload.Features, payload.ContextualBandits)));

        var saved = new StickyAssignmentsDocument("id", "1",
            new Dictionary<string, string> { ["bandit-exp__0"] = "1" });

        var stickyBucketService = new InMemoryStickyBucketService();
        stickyBucketService.SaveAssignments(saved);
        repository.TryMarkAsTracked(Arg.Any<string>()).Returns(true);
        var trackedExposures = 0;
        ContextualBandit trackedBandit = null;

        using var growthBook = new GrowthBook(new Context(new { id = "1" })
        {
            FeatureRepository = repository,
            StickyBucketService = stickyBucketService,
            StickyBucketAssignmentDocs = new Dictionary<string, StickyAssignmentsDocument> { [saved.FormattedAttribute] = saved },
            TrackingCallback = (experiment, _) =>
            {
                trackedExposures++;
                trackedBandit = experiment.ContextualBandit;
            }
        });

        await growthBook.LoadFeatures();

        var result = growthBook.EvalFeature("bandit-feature");

        result.Value.ToString().Should().Be("treatment", "the saved assignment is what a sticky bucket is for");
        result.ExperimentResult.VariationWeights.Should().BeNull(
            "weights of [1, 0] could never have selected treatment, so naming them would misreport how this exposure came about");
        result.ExperimentResult.LeafId.Should().BeNull();
        result.ExperimentResult.BanditVersion.Should().BeNull();
        result.Experiment.ContextualBandit.Should().BeNull("the experiment must not name the leaf its result leaves out");
        trackedExposures.Should().Be(1);
        trackedBandit.Should().BeNull("the tracking callback is handed the same exposure");
    }

    /// <summary>
    /// An experiment passed to Run belongs to the caller, so a sticky bucket being used for one user must not take its
    /// bandit away from the next.
    /// </summary>
    [Fact]
    public void AnExperimentPassedToRunKeepsItsBanditWhenAStickyBucketIsUsed()
    {
        var saved = new StickyAssignmentsDocument("id", "1", new Dictionary<string, string> { ["bandit-exp__0"] = "1" });
        var stickyBucketService = new InMemoryStickyBucketService();
        stickyBucketService.SaveAssignments(saved);
        var bandit = new ContextualBandit { LeafId = 1, VariationWeights = new List<double> { 1, 0 }, BanditVersion = 7 };

        var experiment = new Experiment
        {
            Key = "bandit-exp",
            Variations = new JArray("control", "treatment"),
            HashAttribute = "id",
            Meta = new List<VariationMeta> { new VariationMeta { Key = "0" }, new VariationMeta { Key = "1" } },
            ContextualBandit = bandit
        };

        using var growthBook = new GrowthBook(new Context(new { id = "1" })
        {
            StickyBucketService = stickyBucketService,
            StickyBucketAssignmentDocs = new Dictionary<string, StickyAssignmentsDocument> { [saved.FormattedAttribute] = saved },
            LoggerFactory = NullLoggerFactory.Instance
        });

        growthBook.Run(experiment).StickyBucketUsed.Should().BeTrue();
        experiment.ContextualBandit.Should().BeSameAs(bandit);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnExperimentPassedToRunReportsTheWeightsItWasBucketedWith(bool experimentHasWeights)
    {
        ExperimentResult tracked = null;
        var experiment = new Experiment
        {
            Key = "bandit-exp",
            Variations = new JArray("control", "treatment"),
            HashAttribute = "id",
            Weights = experimentHasWeights ? new List<double> { 0, 1 } : null,
            ContextualBandit = new ContextualBandit { LeafId = 3, VariationWeights = new List<double> { 0.5, 0.5 }, BanditVersion = 7 }
        };

        using var growthBook = new GrowthBook(new Context(new { id = "1" })
        {
            TrackingCallback = (_, result) => tracked = result,
            LoggerFactory = NullLoggerFactory.Instance
        });

        var result = growthBook.Run(experiment);

        var expected = experimentHasWeights ? new List<double> { 0, 1 } : new List<double> { 0.5, 0.5 };
        result.VariationWeights.Should().Equal(expected, "the JavaScript SDK reports the experiment's weights, falling back to the bandit's");
        tracked.VariationWeights.Should().Equal(expected);
        result.LeafId.Should().Be(3);
    }

    /// <summary>
    /// A leaf that can't be evaluated abandons the whole selection instead of letting a later leaf win, so the user
    /// falls back to the rule's own weights.
    /// </summary>
    [Fact]
    public void ALeafThatCannotBeEvaluatedAbandonsTheWholeSelection()
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(@"{
            ""features"": { ""bandit-feature"": { ""defaultValue"": ""default"", ""rules"": [ {
                ""key"": ""bandit-exp"", ""seed"": ""bandit-exp"", ""hashAttribute"": ""id"", ""hashVersion"": 2,
                ""coverage"": 1, ""contextualVariations"": [ ""control"", ""treatment"" ],
                ""weights"": [ 0.3, 0.7 ], ""meta"": [ { ""key"": ""0"" }, { ""key"": ""1"" } ],
                ""contextualBanditRef"": ""cb-bandit"" } ] } },
            ""contextualBandits"": { ""cb-bandit"": { ""banditVersion"": 7,
                ""contexts"": [ null, { ""leafId"": 2, ""condition"": {}, ""weights"": [ 0, 1 ] } ] } }
        }");

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "1" }),
            Features = payload.Features,
            ContextualBandits = payload.ContextualBandits,
            LoggerFactory = NullLoggerFactory.Instance
        });

        var result = growthBook.EvalFeature("bandit-feature").ExperimentResult;

        result.LeafId.Should().Be(ContextualBandit.FallbackLeafId);
        result.VariationWeights.Should().Equal(0.3d, 0.7d);
    }

    [Fact]
    public async Task LoadFeatures_ShouldBucketAgainstTheWeightsSuppliedByThePayload()
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithBandits);
        var repository = Substitute.For<IGrowthBookFeatureRepository, IGrowthBookContextualBanditSource>();

        repository.GetFeatures(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult(payload.Features));
        ((IGrowthBookContextualBanditSource)repository)
            .GetPayload(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult(new FeaturePayload(payload.Features, payload.ContextualBandits)));

        using var growthBook = new GrowthBook(new Context(new { id = "1" }) { FeatureRepository = repository });

        await growthBook.LoadFeatures();

        var result = growthBook.EvalFeature("bandit-feature");

        // The rule's own weights are an even split; the bandit's leaf sends everyone to the first variation.
        result.Value.ToString().Should().Be("control");
        result.ExperimentResult.LeafId.Should().Be(1);
        result.ExperimentResult.BanditVersion.Should().Be(7);
        result.ExperimentResult.VariationWeights.Should().BeEquivalentTo(new[] { 1d, 0d });
    }

    [Fact]
    public async Task ThePayloadsWeightsAreOnlyUsedBesideTheFeaturesTheyCameWith()
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithBandits);
        var repository = Substitute.For<IGrowthBookFeatureRepository, IGrowthBookContextualBanditSource>();

        ((IGrowthBookContextualBanditSource)repository)
            .GetPayload(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult(new FeaturePayload(payload.Features, payload.ContextualBandits)));

        using var growthBook = new GrowthBook(new Context(new { id = "1" }) { FeatureRepository = repository });

        await growthBook.LoadFeatures();

        growthBook.EvalFeature("bandit-feature").ExperimentResult.BanditVersion.Should().Be(7);

        growthBook.Features = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithBandits).Features;

        growthBook.EvalFeature("bandit-feature").ExperimentResult.BanditVersion.Should().BeNull(
            "these features did not arrive with those weights, so nothing vouches that they belong together");
    }

    [Fact]
    public async Task OverlappingLoadsLeaveTheFeaturesBesideTheirOwnWeights()
    {
        // Each payload's leaf picks a different variation of its own rule, so the value and the bandit version
        // together tell whose rules were evaluated against whose weights.
        var payloadA = DistinctPayload("a", banditVersion: 7, leafWeights: "[ 1, 0 ]");
        var payloadB = DistinctPayload("b", banditVersion: 8, leafWeights: "[ 0, 1 ]");
        var a = ("a0", (int?)7);
        var b = ("b1", (int?)8);

        var pending = new Queue<TaskCompletionSource<FeaturePayload>>();
        var repository = Substitute.For<IGrowthBookFeatureRepository, IGrowthBookContextualBanditSource>();

        ((IGrowthBookContextualBanditSource)repository)
            .GetPayload(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(_ => pending.Dequeue().Task);

        using var growthBook = new GrowthBook(new Context(new { id = "1" }) { FeatureRepository = repository });

        // Evaluations record assignments in a plain dictionary, so only one thread evaluates at a time.
        (string, int?) Observe()
        {
            var result = growthBook.EvalFeature("bandit-feature");
            return (result.Value?.ToString(), result.ExperimentResult?.BanditVersion);
        }

        (TaskCompletionSource<FeaturePayload>, Task, TaskCompletionSource<FeaturePayload>, Task) StartTwoLoads()
        {
            var older = new TaskCompletionSource<FeaturePayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            var newer = new TaskCompletionSource<FeaturePayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.Enqueue(older);
            pending.Enqueue(newer);
            var olderLoad = growthBook.LoadFeatures();
            return (older, olderLoad, newer, growthBook.LoadFeatures());
        }

        var answered = new TaskCompletionSource<FeaturePayload>();
        answered.SetResult(payloadA);
        pending.Enqueue(answered);
        await growthBook.LoadFeatures();
        Observe().Should().Be(a);

        var (older, olderLoad, newer, newerLoad) = StartTwoLoads();
        older.SetResult(payloadB);
        await olderLoad;
        Observe().Should().Be(b, "the older request answered first");
        newer.SetResult(payloadA);
        await newerLoad;
        Observe().Should().Be(a, "the newer request answered last");

        (older, olderLoad, newer, newerLoad) = StartTwoLoads();
        newer.SetResult(payloadB);
        await newerLoad;
        Observe().Should().Be(b, "the newer request answered first");
        older.SetResult(payloadA);
        await olderLoad;
        new[] { a, b }.Should().Contain(Observe(), "either payload may stay published, but never half of each");

        for (var round = 0; round < 50; round++)
        {
            (older, olderLoad, newer, newerLoad) = StartTwoLoads();
            older.SetResult(round % 2 == 0 ? payloadA : payloadB);
            newer.SetResult(round % 2 == 0 ? payloadB : payloadA);
            await Task.WhenAll(olderLoad, newerLoad);
            new[] { a, b }.Should().Contain(Observe(), $"two publications at once must leave one whole payload (round {round})");
        }

        // A reader evaluating throughout publications must only ever see a whole payload.
        var reading = true;
        var reads = 0;
        var mixed = new List<(string, int?)>();
        using var readerStarted = new ManualResetEventSlim();
        var reader = new Thread(() =>
        {
            readerStarted.Set();

            while (Volatile.Read(ref reading))
            {
                var seen = Observe();
                reads++;

                if (seen != a && seen != b)
                {
                    mixed.Add(seen);
                }
            }
        });

        reader.Start();
        readerStarted.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();

        try
        {
            for (var round = 0; round < 100; round++)
            {
                (older, olderLoad, newer, newerLoad) = StartTwoLoads();
                older.SetResult(payloadB);
                await olderLoad;
                newer.SetResult(payloadA);
                await newerLoad;
            }
        }
        finally
        {
            Volatile.Write(ref reading, false);
            reader.Join();
        }

        reads.Should().BePositive();
        mixed.Should().BeEmpty("an evaluation must never see one payload's rules beside the other's weights");
    }

    [Fact]
    public void GetVariationsReturnsTheContextualVariationsOfABanditRule()
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithBandits);
        var withBoth = new FeatureRule { Variations = new JArray("off", "on"), ContextualVariations = new JArray("control", "treatment") };
        var ordinary = new FeatureRule { Variations = new JArray("off", "on") };

        payload.Features["bandit-feature"].Rules[0].GetVariations<string[]>().Should().Equal("control", "treatment");
        withBoth.GetVariations<string[]>().Should().Equal(new[] { "control", "treatment" }, "evaluation reads the contextual variations first");
        ordinary.GetVariations<string[]>().Should().Equal("off", "on");
    }

    private static FeaturePayload DistinctPayload(string name, int banditVersion, string leafWeights)
    {
        var json = PayloadWithBandits
            .Replace(@"""control"", ""treatment""", $@"""{name}0"", ""{name}1""")
            .Replace(@"""banditVersion"": 7", $@"""banditVersion"": {banditVersion}")
            .Replace(@"""weights"": [ 1, 0 ]", $@"""weights"": {leafWeights}");
        var payload = JsonConvert.DeserializeObject<PayloadShape>(json);

        return new FeaturePayload(payload.Features, payload.ContextualBandits);
    }

    [Fact]
    public async Task LoadFeatures_WhenThePayloadHasNoBandits_ShouldKeepTheOnesFromTheContext()
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithBandits);
        var repository = Substitute.For<IGrowthBookFeatureRepository, IGrowthBookContextualBanditSource>();

        repository.GetFeatures(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult(payload.Features));
        ((IGrowthBookContextualBanditSource)repository)
            .GetPayload(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult(new FeaturePayload(payload.Features, null)));

        var context = new Context(new { id = "1" })
        {
            FeatureRepository = repository,
            ContextualBandits = payload.ContextualBandits
        };

        using var growthBook = new GrowthBook(context);

        await growthBook.LoadFeatures();

        // A payload that carries no definitions must not wipe out the ones the caller supplied.
        growthBook.EvalFeature("bandit-feature").ExperimentResult.LeafId.Should().Be(1);
    }

    [Fact]
    public async Task LoadFeatures_WhenALaterPayloadWithdrawsABandit_ShouldStopUsingItsWeights()
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithBandits);
        var repository = Substitute.For<IGrowthBookFeatureRepository, IGrowthBookContextualBanditSource>();

        repository.GetFeatures(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult(payload.Features));
        ((IGrowthBookContextualBanditSource)repository)
            .GetPayload(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult(new FeaturePayload(payload.Features, payload.ContextualBandits)));

        using var growthBook = new GrowthBook(new Context(new { id = "1" }) { FeatureRepository = repository });

        await growthBook.LoadFeatures();

        growthBook.EvalFeature("bandit-feature").ExperimentResult.LeafId.Should().Be(1,
            "the first payload supplied the bandit");

        // The backend has withdrawn the bandit; the rules referencing it are still being served.
        ((IGrowthBookContextualBanditSource)repository)
            .GetPayload(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult(new FeaturePayload(payload.Features, null)));

        await growthBook.LoadFeatures();

        var result = growthBook.EvalFeature("bandit-feature");

        result.ExperimentResult.LeafId.Should().BeNull(
            "a definition the payload no longer carries must not keep bucketing users under a version the backend has stopped publishing");
        result.ExperimentResult.VariationWeights.Should().BeNull();
        result.ExperimentResult.BanditVersion.Should().BeNull();
    }

    [Fact]
    public void UpdateAttributes_ShouldAdoptTheBanditsThatCameWithTheRemoteEvaluation()
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithBandits);
        var repository = Substitute.For<IGrowthBookFeatureRepository, IGrowthBookContextualBanditSource>();

        // A remote refresh is the only thing that ever runs here: no load precedes it, so nothing else could
        // have supplied the definitions the new rules reference.
        ((IGrowthBookContextualBanditSource)repository)
            .GetPayloadWithContext(Arg.Any<Context>(), Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult(new FeaturePayload(payload.Features, payload.ContextualBandits)));

        using var growthBook = new GrowthBook(new Context(new { id = "1" })
        {
            FeatureRepository = repository,
            RemoteEval = true,
            ClientKey = "sdk-key",
            ApiHost = "https://api.example.test"
        });

        growthBook.UpdateAttributes(new { id = "2" });

        var result = growthBook.EvalFeature("bandit-feature");

        result.ExperimentResult.LeafId.Should().Be(1,
            "an attribute change fetches a whole payload, so its bandits have to be adopted alongside its features");
        result.ExperimentResult.BanditVersion.Should().Be(7);
    }

    [Fact]
    public async Task TheTrackingCallbackShouldSeeTheBanditDetailsOfTheExposure()
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithBandits);
        var repository = Substitute.For<IGrowthBookFeatureRepository, IGrowthBookContextualBanditSource>();

        repository.GetFeatures(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult(payload.Features));
        ((IGrowthBookContextualBanditSource)repository)
            .GetPayload(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult(new FeaturePayload(payload.Features, payload.ContextualBandits)));

        // The repository owns the de-duplication of tracked exposures; a substitute reports every key as
        // already seen, which would silence the callback for reasons unrelated to this test.
        repository.TryMarkAsTracked(Arg.Any<string>()).Returns(true);

        // Read inside the callback rather than held as a reference. A real callback serializes the exposure and
        // sends it; keeping the object and asserting afterwards would see the fields the caller fills in later
        // and pass whether or not the callback ever saw them.
        var callbacks = 0;
        int? trackedLeafId = null;
        int? trackedBanditVersion = null;
        double[] trackedWeights = null;

        using var growthBook = new GrowthBook(new Context(new { id = "1" })
        {
            FeatureRepository = repository,
            TrackingCallback = (experiment, result) =>
            {
                callbacks++;
                trackedLeafId = result.LeafId;
                trackedBanditVersion = result.BanditVersion;
                trackedWeights = result.VariationWeights?.ToArray();
            }
        });

        await growthBook.LoadFeatures();

        growthBook.EvalFeature("bandit-feature");

        // The callback is what reaches the warehouse, so a null here means the exposure can never be attributed
        // to the weights that produced it, however correct the returned result looks afterwards.
        callbacks.Should().Be(1);
        trackedLeafId.Should().Be(1);
        trackedBanditVersion.Should().Be(7);
        trackedWeights.Should().BeEquivalentTo(new[] { 1d, 0d });
    }

    [Fact]
    public async Task TheCacheIsHandedTheFeaturesAndTheWeightsInOneWrite()
    {
        var cache = Substitute.For<IGrowthBookFeatureCache, IGrowthBookPayloadCache>();
        FeaturePayload stored = null;

        ((IGrowthBookPayloadCache)cache).RefreshWith(Arg.Do<FeaturePayload>(payload => stored = payload), Arg.Any<CancellationToken?>())
            .Returns(Task.CompletedTask);

        var worker = new FeatureRefreshWorker(
            Substitute.For<ILogger<FeatureRefreshWorker>>(),
            new StubHttpClientFactory(PayloadWithBandits),
            new GrowthBookConfigurationOptions { PreferServerSentEvents = false },
            cache);

        await worker.RefreshCacheFromApi();

        await cache.DidNotReceive().RefreshWith(Arg.Any<IDictionary<string, Feature>>(), Arg.Any<CancellationToken?>());
        stored.Features.Should().ContainKey("bandit-feature");
        stored.ContextualBandits["cb-bandit"].BanditVersion.Should().Be(7,
            "the features and the weights have to be stored as the pair they arrived as, not written one after the other");
    }

    [Fact]
    public async Task ALoadThatWaitedForARefreshThatBroughtNothingFails()
    {
        var worker = Substitute.For<IGrowthBookFeatureRefreshWorker>();

        worker.RefreshCacheFromApi(Arg.Any<CancellationToken?>()).Returns(Task.FromResult<IDictionary<string, Feature>>(null));

        var repository = new FeatureRepository(Substitute.For<ILogger<FeatureRepository>>(), new InMemoryFeatureCache(60), worker);

        using var growthBook = new GrowthBook(new Context(new { id = "1" }) { FeatureRepository = repository });

        var result = await growthBook.LoadFeaturesWithResult();

        result.Success.Should().BeFalse("the cache is still empty, so an empty feature set would be passed off as a successful load");
    }

    [Fact]
    public async Task AContextualReadThatWaitedForARefreshThatBroughtNothingReturnsNull()
    {
        var worker = Substitute.For<IGrowthBookFeatureRefreshWorker>();

        worker.RefreshCacheFromApi(Arg.Any<CancellationToken?>()).Returns(Task.FromResult<IDictionary<string, Feature>>(null));

        var repository = new FeatureRepository(Substitute.For<ILogger<FeatureRepository>>(), new InMemoryFeatureCache(60), worker);

        var features = await repository.GetFeaturesWithContext(new Context { RemoteEval = false });

        features.Should().BeNull("a failed load is reported as no features, as GetFeatures reports it");
    }

    [Fact]
    public async Task ACacheThatCannotStoreBanditsIsReportedOnce()
    {
        var logger = new CapturingLogger();
        var cache = Substitute.For<IGrowthBookFeatureCache>();

        cache.RefreshWith(Arg.Any<IDictionary<string, Feature>>(), Arg.Any<CancellationToken?>()).Returns(Task.CompletedTask);

        var worker = new FeatureRefreshWorker(
            logger,
            new StubHttpClientFactory(PayloadWithBandits),
            new GrowthBookConfigurationOptions { PreferServerSentEvents = false },
            cache);

        await worker.RefreshCacheFromApi();
        await worker.RefreshCacheFromApi();

        logger.Warnings.Should().ContainSingle(message => message.Contains(nameof(IGrowthBookPayloadCache)),
            "the definitions are being dropped, which a Debug line about a missing bandit does not explain");
    }

    [Theory]
    [InlineData("[ 1, 0, 0 ]", 1)]
    [InlineData("[ 0.5, 0.2 ]", 1)]
    [InlineData("[ 1, 0 ]", 0)]
    public void ALeafWhoseWeightsBucketingCannotUseIsReportedOnce(string leafWeights, int expectedWarnings)
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithBandits.Replace(@"""weights"": [ 1, 0 ]", @"""weights"": " + leafWeights));
        var logger = new CapturingLogger();

        using var growthBook = CreateLogged(payload, logger);

        var result = growthBook.EvalFeature("bandit-feature").ExperimentResult;
        growthBook.UpdateAttributes(new Dictionary<string, object> { ["id"] = "2" });
        growthBook.EvalFeature("bandit-feature");

        logger.Warnings.Where(message => message.Contains("cb-bandit")).Should().HaveCount(expectedWarnings);
        result.VariationWeights.Should().Equal(JArray.Parse(leafWeights).Values<double>(),
            "tracking reports the leaf's weights as the JavaScript SDK does");
    }

    [Fact]
    public void EachFeatureSharingABanditIsReportedForItsOwnVariations()
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithBandits.Replace(@"""weights"": [ 1, 0 ]", @"""weights"": [ 1, 0, 0 ]"));
        payload.Features["other-bandit-feature"] = payload.Features["bandit-feature"];
        var logger = new CapturingLogger();

        using var growthBook = CreateLogged(payload, logger);

        growthBook.EvalFeature("bandit-feature");
        growthBook.EvalFeature("other-bandit-feature");

        logger.Warnings.Where(message => message.Contains("cb-bandit")).Should().HaveCount(2);
    }

    [Fact]
    public void ALeafOnARuleThatCannotRunIsNotReported()
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithBandits.Replace(@"""contextualVariations"": [ ""control"", ""treatment"" ]", @"""contextualVariations"": [ ""control"" ]"));
        var logger = new CapturingLogger();

        using var growthBook = CreateLogged(payload, logger);

        growthBook.EvalFeature("bandit-feature").Source.Should().Be(FeatureResult.SourceId.DefaultValue);

        logger.Warnings.Where(message => message.Contains("cb-bandit")).Should().BeEmpty("no user is bucketed, with equal weights or any others");
    }

    [Fact]
    public void ALeafConditionThatCannotBeEvaluatedDoesNotReachTheLog()
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithBandits.Replace(@"""condition"": {}", @"""condition"": { ""id"": { ""$exists"": ""synthetic-secret"" } }"));
        var logger = new CapturingLogger();

        using var growthBook = CreateLogged(payload, logger);

        growthBook.EvalFeature("bandit-feature").ExperimentResult.LeafId.Should().Be(ContextualBandit.FallbackLeafId);

        logger.Warnings.Should().Contain(message => message.Contains("leaf selection failed"));
        string.Join("\n", logger.Warnings).Should().NotContain("synthetic-secret");
    }

    private static GrowthBook CreateLogged(PayloadShape payload, CapturingLogger logger)
    {
        var loggerFactory = Substitute.For<ILoggerFactory>();
        loggerFactory.CreateLogger(Arg.Any<string>()).Returns(logger);

        return new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "1" }),
            Features = payload.Features,
            ContextualBandits = payload.ContextualBandits,
            LoggerFactory = loggerFactory
        });
    }

    internal sealed class CapturingLogger : ILogger<FeatureRefreshWorker>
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

    [Fact]
    public void ABanditRulesHashAttributeIsAStickyBucketIdentifier()
    {
        var features = new Dictionary<string, Feature>
        {
            ["bandit-feature"] = new Feature
            {
                Rules = new List<FeatureRule>
                {
                    new FeatureRule { HashAttribute = "deviceId", ContextualVariations = new JArray("control", "treatment"), ContextualBanditRef = "cb-bandit" }
                }
            }
        };

        var identifiers = global::GrowthBook.Utilities.ExperimentUtilities.DeriveIdentifierAttributes(
            features, null, new JObject { ["id"] = "user-1", ["deviceId"] = "device-1" });

        identifiers.Should().Contain("deviceId||device-1",
            "the rule assigns variations, so the user's documents under that attribute have to be loaded, as the JavaScript SDK does");
    }

    private sealed class PayloadShape
    {
        public IDictionary<string, Feature> Features { get; set; }
        public IDictionary<string, ContextualBanditDefinition> ContextualBandits { get; set; }
    }

    private static FeatureRefreshWorker CreateWorker(string payloadJson, IGrowthBookFeatureCache cache)
    {
        var config = new GrowthBookConfigurationOptions { PreferServerSentEvents = false };

        return new FeatureRefreshWorker(
            Substitute.For<ILogger<FeatureRefreshWorker>>(),
            new StubHttpClientFactory(payloadJson),
            config,
            cache);
    }

    private sealed class StubHttpClientFactory : HttpClientFactory
    {
        private readonly string _payloadJson;

        public StubHttpClientFactory(string payloadJson) => _payloadJson = payloadJson;

        protected internal override HttpClient CreateClient(System.Func<HttpClient, HttpClient> configure) =>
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

    /// <summary>
    /// A cache written before bandits existed holds features alone, and another process may have refreshed it with a
    /// payload this one never saw. Nothing there says which payload the features came from, so they are served as
    /// they are and no definitions are paired with them.
    /// </summary>
    [Fact]
    public async Task AFeaturesOnlyCacheServesItsFeaturesWithNoDefinitions()
    {
        var cached = new Dictionary<string, Feature> { ["cache-flag"] = new Feature { DefaultValue = true } };

        var cache = Substitute.For<IGrowthBookFeatureCache>();
        cache.IsCacheExpired.Returns(false);
        cache.FeatureCount.Returns(cached.Count);
        cache.GetFeatures(Arg.Any<CancellationToken?>()).Returns(cached);

        var repository = new FeatureRepository(Substitute.For<ILogger<FeatureRepository>>(), cache, Substitute.For<IGrowthBookFeatureRefreshWorker>());

        var result = await ((IGrowthBookContextualBanditSource)repository).GetPayload();

        result.Features.Should().ContainKey("cache-flag", "the cache is what is being served, so it decides");
        result.ContextualBandits.Should().BeNull();
    }

    [Fact]
    public async Task AFeaturesOnlyCacheServesWhatAWaitedRefreshFetched()
    {
        var fetched = new Dictionary<string, Feature> { ["fetched-flag"] = new Feature { DefaultValue = true } };

        var cache = Substitute.For<IGrowthBookFeatureCache>();
        cache.IsCacheExpired.Returns(true);
        cache.FeatureCount.Returns(0);
        cache.GetFeatures(Arg.Any<CancellationToken?>()).Returns(new Dictionary<string, Feature>());

        var worker = Substitute.For<IGrowthBookFeatureRefreshWorker>();
        worker.RefreshCacheFromApi(Arg.Any<CancellationToken?>()).Returns(fetched);

        var repository = new FeatureRepository(Substitute.For<ILogger<FeatureRepository>>(), cache, worker);

        var result = await ((IGrowthBookContextualBanditSource)repository).GetPayload();

        result.Features.Should().ContainKey("fetched-flag", "like GetFeatures, a call that waited for the refresh serves what it fetched");
        result.ContextualBandits.Should().BeNull();
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task ACacheThatLostThePayloadStillServesWhatAWaitedRefreshFetched(bool readsNull, int fetchedCount)
    {
        var cache = Substitute.For<IGrowthBookFeatureCache, IGrowthBookPayloadCache>();
        cache.IsCacheExpired.Returns(true);
        ((IGrowthBookPayloadCache)cache).GetPayload().ReturnsForAnyArgs(readsNull ? null : new FeaturePayload(new Dictionary<string, Feature>(), null));

        var worker = Substitute.For<IGrowthBookFeatureRefreshWorker>();
        var fetched = Enumerable.Range(0, fetchedCount).ToDictionary(i => $"flag-{i}", i => new Feature());
        worker.RefreshCacheFromApi().ReturnsForAnyArgs(fetched);

        var payload = await new FeatureRepository(NullLogger<FeatureRepository>.Instance, cache, worker).GetPayload();

        payload.Features.Should().BeSameAs(fetched, "the API answered, even though the cache's store is down");
    }

    [Fact]
    public async Task ALoadThatDidNotWaitFailsWhenThePayloadCannotBeRead()
    {
        var cache = Substitute.For<IGrowthBookFeatureCache, IGrowthBookPayloadCache>();
        ((IGrowthBookPayloadCache)cache).GetPayload().ReturnsForAnyArgs((FeaturePayload)null);
        cache.GetFeatures().ReturnsForAnyArgs(new Dictionary<string, Feature>());

        var payload = await new FeatureRepository(NullLogger<FeatureRepository>.Instance, cache, Substitute.For<IGrowthBookFeatureRefreshWorker>()).GetPayload();

        payload.Should().BeNull("a payload without features would turn every flag off");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APayloadWithoutFeaturesKeepsItsDefinitions(bool waitsForARefresh)
    {
        var cache = new InMemoryFeatureCache(60);
        await cache.RefreshWith(new FeaturePayload(new Dictionary<string, Feature>(), JsonConvert.DeserializeObject<PayloadShape>(PayloadWithBandits).ContextualBandits));

        var worker = Substitute.For<IGrowthBookFeatureRefreshWorker>();
        worker.RefreshCacheFromApi().ReturnsForAnyArgs(new Dictionary<string, Feature>());

        var payload = await new FeatureRepository(NullLogger<FeatureRepository>.Instance, cache, worker).GetPayload(new GrowthBookRetrievalOptions { ForceRefresh = waitsForARefresh });

        payload.ContextualBandits.Should().ContainKey("cb-bandit");
    }

    /// <summary>
    /// The built-in cache can hold a payload whole, so it is the one place the pair is known rather than inferred.
    /// A refresh carrying features alone has to retire the definitions stored beside them.
    /// </summary>
    [Fact]
    public async Task AFeaturesOnlyRefreshRetiresTheDefinitionsStoredBeforeIt()
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithBandits);
        var cache = new InMemoryFeatureCache(60);

        await ((IGrowthBookPayloadCache)cache).RefreshWith(new FeaturePayload(payload.Features, payload.ContextualBandits));

        var stored = await ((IGrowthBookPayloadCache)cache).GetPayload();
        stored.ContextualBandits.Should().ContainKey("cb-bandit", "the payload was stored whole");

        await cache.RefreshWith(payload.Features);

        var afterFeaturesOnly = await ((IGrowthBookPayloadCache)cache).GetPayload();
        afterFeaturesOnly.ContextualBandits.Should().BeNull(
            "a refresh that carries no definitions leaves none that can be claimed to belong to these features");
    }

    /// <summary>
    /// A repository is shared, but a remote evaluation answers for one user. Reading the definitions off
    /// the repository after the call lets a second user's response arrive in between, so the first caller
    /// adopts features evaluated for somebody else.
    /// </summary>
    [Fact]
    public async Task ConcurrentRemoteLoadsEachKeepTheirOwnAnswer()
    {
        var firstUser = new Dictionary<string, Feature> { ["first-user-flag"] = new Feature { DefaultValue = true } };
        var secondUser = new Dictionary<string, Feature> { ["second-user-flag"] = new Feature { DefaultValue = true } };

        var repository = Substitute.For<IGrowthBookFeatureRepository, IGrowthBookContextualBanditSource>();

        var firstEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        ((IGrowthBookContextualBanditSource)repository)
            .GetPayloadWithContext(Arg.Any<Context>(), Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    firstEntered.TrySetResult(true);

                    return Task.Run(async () =>
                    {
                        await secondFinished.Task;
                        return new FeaturePayload(firstUser, null);
                    });
                }

                return Task.FromResult(new FeaturePayload(secondUser, null));
            });

        using var first = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            RemoteEval = true,
            ClientKey = "sdk-key",
            ApiHost = "https://api.example.test"
        });

        using var second = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-2" }),
            FeatureRepository = repository,
            RemoteEval = true,
            ClientKey = "sdk-key",
            ApiHost = "https://api.example.test"
        });

        var firstLoad = first.LoadFeaturesWithResult();

        await firstEntered.Task;

        await second.LoadFeaturesWithResult();
        secondFinished.TrySetResult(true);

        await firstLoad;

        first.Features.Should().ContainKey("first-user-flag", "each caller keeps the answer evaluated for its own user");
        first.Features.Should().NotContainKey("second-user-flag");
        second.Features.Should().ContainKey("second-user-flag");
    }

    /// <summary>
    /// The published dictionary belongs to every instance built on the repository. Instances see what the
    /// repository changes in it, and disposing one instance must not clear it for all of them.
    /// </summary>
    [Fact]
    public async Task DisposingOneInstanceDoesNotEmptyThePublishedPayload()
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(PayloadWithBandits);
        var published = new FeaturePayload(payload.Features, payload.ContextualBandits);

        var repository = Substitute.For<IGrowthBookFeatureRepository, IGrowthBookContextualBanditSource>();

        ((IGrowthBookContextualBanditSource)repository)
            .GetPayload(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(_ => Task.FromResult(published));

        var first = new GrowthBook(new Context { Attributes = JObject.FromObject(new { id = "1" }), FeatureRepository = repository });
        using var second = new GrowthBook(new Context { Attributes = JObject.FromObject(new { id = "2" }), FeatureRepository = repository });

        await first.LoadFeatures();
        await second.LoadFeatures();

        published.Features["added-later"] = new Feature();
        second.Features.Should().ContainKey("added-later");

        first.Dispose();

        published.Features.Should().ContainKey("bandit-feature", "the published payload is not one instance's to clear");
        second.Features.Should().ContainKey("bandit-feature", "and another instance still holding it must keep its own");

        await second.LoadFeatures();

        second.Features.Should().ContainKey("bandit-feature", "a later load must not adopt an emptied map");
    }
}
