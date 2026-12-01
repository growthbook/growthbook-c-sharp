using System.Collections.Generic;
using FluentAssertions;
using GrowthBook.Evaluation;
using GrowthBook.MultiUser;
using GrowthBook.MultiUser.Configuration;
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
}
