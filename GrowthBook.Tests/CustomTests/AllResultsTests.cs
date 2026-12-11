using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using GrowthBook.Evaluation;
using GrowthBook.MultiUser;
using GrowthBook.MultiUser.Configuration;
using GrowthBook.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace GrowthBook.Tests.CustomTests;

/// <summary>
/// Pins what <see cref="GrowthBook.GetAllResults"/> records. The main consumer is a debug or admin
/// endpoint answering "which experiments is this user in", and in backend use experiments arrive
/// mostly through feature rules rather than a direct Run - so a version that only recorded direct
/// calls would be empty in practice. These assert the feature-rule path is recorded too, and stay in
/// the suite so it cannot quietly stop being.
/// </summary>
public class AllResultsTests : UnitTest
{
    private static Feature ExperimentFeature(string experimentKey) => new Feature
    {
        DefaultValue = false,
        Rules = new List<FeatureRule>
        {
            new FeatureRule
            {
                Key = experimentKey,
                Variations = new JArray(false, true),
                Coverage = 1d,
                Meta = new List<VariationMeta> { new VariationMeta { Key = "0" }, new VariationMeta { Key = "1" } }
            }
        }
    };

    private static GrowthBook NewInstance() => new GrowthBook(new Context
    {
        Attributes = JObject.FromObject(new { id = "user-1" }),
        Features = new Dictionary<string, Feature>
        {
            ["first"] = ExperimentFeature("first-experiment"),
            ["second"] = ExperimentFeature("second-experiment")
        }
    });

    private static Experiment DirectExperiment(string key) => new Experiment
    {
        Key = key,
        Variations = new JArray(0, 1),
        Coverage = 1d
    };

    [Fact]
    public void ItIsEmptyBeforeAnythingIsEvaluated()
    {
        using var growthBook = NewInstance();

        growthBook.GetAllResults().Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void AnExperimentTriggeredByAFeatureRuleIsRecorded()
    {
        using var growthBook = NewInstance();

        growthBook.EvalFeature("first");

        growthBook.GetAllResults().Should().ContainKey("first-experiment",
            "experiments reach a backend SDK mostly through feature rules, so recording only direct Run " +
            "calls would leave this empty for the typical consumer");
    }

    [Fact]
    public void TheRecordedResultCarriesTheAssignment()
    {
        using var growthBook = NewInstance();

        growthBook.EvalFeature("first");

        var assignment = growthBook.GetAllResults()["first-experiment"];

        assignment.Experiment.Key.Should().Be("first-experiment");
        assignment.Result.InExperiment.Should().BeTrue();
    }

    [Fact]
    public void DirectAndFeatureTriggeredResultsCoexist()
    {
        using var growthBook = NewInstance();

        growthBook.EvalFeature("first");
        growthBook.Run(DirectExperiment("direct-experiment"));

        growthBook.GetAllResults().Keys.Should().BeEquivalentTo(new[] { "first-experiment", "direct-experiment" });
    }

    [Fact]
    public void SeveralFeatureRulesAreAllRecorded()
    {
        using var growthBook = NewInstance();

        growthBook.EvalFeature("first");
        growthBook.EvalFeature("second");

        growthBook.GetAllResults().Keys.Should().BeEquivalentTo(new[] { "first-experiment", "second-experiment" });
    }

    [Fact]
    public void TheLastWriteWinsOnAKeyCollision()
    {
        using var growthBook = NewInstance();

        growthBook.Run(DirectExperiment("same-key"));

        growthBook.Attributes = JObject.FromObject(new { id = "user-2" });

        var second = growthBook.Run(DirectExperiment("same-key"));

        growthBook.GetAllResults().Should().HaveCount(1);
        growthBook.GetAllResults()["same-key"].Result.HashValue.Should().Be(second.HashValue,
            "a repeated key overwrites rather than accumulating, matching the direct Run behaviour");
    }

    [Fact]
    public void AnExperimentWithNoKeyIsNotTracked()
    {
        using var growthBook = NewInstance();

        var result = growthBook.Run(new Experiment { Variations = new JArray(0, 1), Coverage = 1d });

        growthBook.GetAllResults().Should().BeEmpty("there is nothing to key the assignment by");

        result.Should().NotBeNull(
            "not tracking it must not cost the caller the evaluation itself - the dictionary lookup used " +
            "to throw, Run swallowed that, and the caller was handed null instead of the result");
    }

    [Fact]
    public void TheClientRunsAnExperimentWithNoKey()
    {
        using var client = new GrowthBookClient(new Options { ClientKey = "sdk-test", LoggerFactory = NullLoggerFactory.Instance });

        var result = client.Run(
            new Experiment { Variations = new JArray(0, 1), Coverage = 1d },
            new UserContext { Attributes = JObject.FromObject(new { id = "user-1" }) });

        result.InExperiment.Should().BeTrue();
    }

    [Fact]
    public void SubscribersHearAboutEveryRunOfAnExperimentWithNoKey()
    {
        using var growthBook = NewInstance();
        var heard = 0;
        using var subscription = growthBook.Subscribe((_, _) => heard++);

        growthBook.Run(new Experiment { Variations = new JArray(0, 1), Coverage = 1d });
        growthBook.Run(new Experiment { Variations = new JArray(0, 1), Coverage = 1d });

        heard.Should().Be(2, "with no key there is nothing to compare a run against, so none is held back");
    }

    /// <summary>
    /// A user that hashing alone puts in variation 0, so a result of 1 can only come from an override.
    /// </summary>
    private static string UserHashedIntoVariationZero(string experimentKey)
    {
        for (var i = 0; i < 100; i++)
        {
            using var plain = new GrowthBook(new Context { Attributes = JObject.FromObject(new { id = $"user-{i}" }) });
            if (plain.Run(new Experiment { Key = experimentKey, Variations = new JArray(0, 1), Coverage = 1d }).VariationId == 0)
            {
                return $"user-{i}";
            }
        }

        throw new InvalidOperationException("no user hashed into variation 0");
    }

    [Fact]
    public void AnEmptyKeyIsStillAKey()
    {
        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = UserHashedIntoVariationZero("") }),
            ForcedVariations = new Dictionary<string, int> { [""] = 1 }
        });

        var result = growthBook.Run(new Experiment { Key = "", Variations = new JArray(0, 1), Coverage = 1d });

        result.VariationId.Should().Be(1, "only a null key breaks the dictionary, so \"\" is forced like any other key");
        growthBook.GetAllResults().Should().ContainKey("");
    }

    [Fact]
    public void AQueryParameterWithoutANameDoesNotForceAnExperimentWithNoKey()
    {
        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = UserHashedIntoVariationZero(null) }),
            Url = "https://example.test/?1"
        });

        growthBook.Run(new Experiment { Variations = new JArray(0, 1), Coverage = 1d }).VariationId.Should().Be(0,
            "ParseQueryString files a parameter without a name under the null key, which is not this experiment's");
    }

    [Fact]
    public void AnExperimentWithNoKeyDoesNotDisturbWhatWasAlreadyRecorded()
    {
        using var growthBook = NewInstance();

        growthBook.EvalFeature("first");

        growthBook.Run(new Experiment { Variations = new JArray(0, 1), Coverage = 1d });

        growthBook.GetAllResults().Should().ContainKey("first-experiment");
    }

    [Fact]
    public void TeardownClearsTheResults()
    {
        var growthBook = NewInstance();

        growthBook.EvalFeature("first");
        growthBook.GetAllResults().Should().NotBeEmpty();

        growthBook.Dispose();

        growthBook.GetAllResults().Should().BeEmpty();
    }

    [Fact]
    public void AFeatureThatMatchesNoExperimentRecordsNothing()
    {
        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = new Dictionary<string, Feature> { ["plain"] = new Feature { DefaultValue = true } }
        });

        growthBook.IsOn("plain").Should().BeTrue();

        growthBook.GetAllResults().Should().BeEmpty("a feature with no experiment rule assigns nothing");
    }

    [Fact]
    public void ItIsReachableThroughTheInterface()
    {
        using IGrowthBook growthBook = NewInstance();

        growthBook.EvalFeature("first");

        growthBook.GetAllResults().Should().ContainKey("first-experiment",
            "a DI-injected consumer serving a debug endpoint only sees IGrowthBook");
    }

    [Fact]
    public void AnExperimentWithNoKeyBucketsUsersAsTheJavaScriptSdkDoes()
    {
        var users = Enumerable.Range(0, 50).Select(i => $"user-{i}").ToList();

        int[] Variations(string key) => users.Select(id =>
        {
            using var growthBook = new GrowthBook(new Context { Attributes = JObject.FromObject(new { id }) });
            return growthBook.Run(new Experiment { Key = key, Variations = new JArray(0, 1), Coverage = 1d }).VariationId;
        }).ToArray();

        Variations(null).Should().Equal(Variations("undefined"),
            "the JavaScript SDK hashes a missing key, with no seed, as the text \"undefined\"");
    }

    [Fact]
    public void AnExperimentWithNoKeyDoesNotReuseTheStickyAssignmentOfAnEmptyKey()
    {
        var user = UserHashedIntoVariationZero(null);
        var saved = new StickyAssignmentsDocument("id", user, new Dictionary<string, string> { ["__0"] = "1" });
        var service = new InMemoryStickyBucketService();
        service.SaveAssignments(saved);

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = user }),
            StickyBucketService = service,
            StickyBucketAssignmentDocs = new Dictionary<string, StickyAssignmentsDocument> { [saved.FormattedAttribute] = saved }
        });

        var result = growthBook.Run(new Experiment
        {
            Variations = new JArray(0, 1),
            Coverage = 1d,
            Meta = new List<VariationMeta> { new VariationMeta { Key = "0" }, new VariationMeta { Key = "1" } }
        });

        result.VariationId.Should().Be(0, "\"__0\" belongs to the experiment whose key is empty");
        result.StickyBucketUsed.Should().BeFalse();
        service.GetAssignments("id", user).Assignments.Should().Contain(new KeyValuePair<string, string>("undefined__0", "0"))
            .And.Contain(new KeyValuePair<string, string>("__0", "1"));
    }

    [Fact]
    public void AnExperimentWithNoKeyReusesItsOwnStickyAssignment()
    {
        var user = UserHashedIntoVariationZero(null);
        var saved = new StickyAssignmentsDocument("id", user, new Dictionary<string, string> { ["undefined__0"] = "1" });
        var service = new InMemoryStickyBucketService();
        service.SaveAssignments(saved);

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = user }),
            StickyBucketService = service,
            StickyBucketAssignmentDocs = new Dictionary<string, StickyAssignmentsDocument> { [saved.FormattedAttribute] = saved }
        });

        var result = growthBook.Run(new Experiment
        {
            Variations = new JArray(0, 1),
            Coverage = 1d,
            Meta = new List<VariationMeta> { new VariationMeta { Key = "0" }, new VariationMeta { Key = "1" } }
        });

        result.VariationId.Should().Be(1, "the saved choice is kept under \"undefined__0\", as the JavaScript SDK keeps it");
        result.StickyBucketUsed.Should().BeTrue();
    }

    [Fact]
    public void AnExperimentWithNoKeyIsTrackedApartFromAnEmptyKey()
    {
        var tracked = new List<string>();

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            TrackingCallback = (experiment, _) => tracked.Add(experiment.Key ?? "(none)")
        });

        growthBook.Run(EveryoneInVariationZero(null));
        growthBook.Run(EveryoneInVariationZero(""));
        growthBook.Run(EveryoneInVariationZero(null));

        tracked.Should().Equal("(none)", "");
    }

    [Fact]
    public void TheClientTracksAnExperimentWithNoKeyApartFromAnEmptyKey()
    {
        var tracked = new List<string>();

        using var client = new GrowthBookClient(new Options
        {
            ClientKey = "sdk-test",
            BackgroundSync = false,
            LoggerFactory = NullLoggerFactory.Instance,
            TrackingCallback = (experiment, _) => tracked.Add(experiment.Key ?? "(none)")
        });

        var user = new UserContext { Attributes = JObject.FromObject(new { id = "user-1" }), TrackedExperiments = new HashSet<string>() };

        client.Run(EveryoneInVariationZero(null), user);
        client.Run(EveryoneInVariationZero(""), user);
        client.Run(EveryoneInVariationZero(null), user);

        tracked.Should().Equal("(none)", "");
    }

    private static Experiment EveryoneInVariationZero(string key) =>
        new Experiment { Key = key, Variations = new JArray(0, 1), Weights = new List<double> { 1, 0 }, Coverage = 1d };
}
