using System.Collections.Generic;
using FluentAssertions;
using Newtonsoft.Json;
using Xunit;

namespace GrowthBook.Tests.CustomTests;

/// <summary>
/// Covers a bandit whose variation list grew after it was first created.
/// </summary>
public class ContextualBanditVariationChangeTests
{
    private const string ThreeArmPayload = @"{
        ""features"": { ""bandit-feature"": { ""defaultValue"": ""default"", ""rules"": [ {
            ""key"": ""bandit-exp"", ""seed"": ""bandit-exp"", ""hashAttribute"": ""id"", ""hashVersion"": 2,
            ""coverage"": 1, ""contextualVariations"": [ ""control"", ""treatment"", ""added"" ],
            ""weights"": [ 1, 0, 0 ], ""meta"": [ { ""key"": ""0"" }, { ""key"": ""1"" }, { ""key"": ""2"" } ],
            ""contextualBanditRef"": ""cb-bandit"" } ] } },
        ""contextualBandits"": { ""cb-bandit"": { ""banditVersion"": 8, ""contexts"": [
            { ""leafId"": 1, ""condition"": { ""plan"": ""enterprise"" }, ""weights"": [ 0, 0, 1 ] },
            { ""leafId"": 2, ""condition"": {}, ""weights"": [ 0, 1, 0 ] } ] } }
    }";

    [Fact]
    public void AThreeArmLeafAssignsTheVariationThatWasAddedLast()
    {
        var result = EvaluateAs(new { id = "u1", plan = "enterprise" });

        // The rule's own weights still send everyone to the first arm; the matching leaf overrides them.
        result.Value.ToString().Should().Be("added");
        result.Source.Should().Be(FeatureResult.SourceId.Experiment);
        result.ExperimentResult.InExperiment.Should().BeTrue();
        result.ExperimentResult.VariationId.Should().Be(2);
        result.ExperimentResult.LeafId.Should().Be(1);
        result.ExperimentResult.VariationWeights.Should().Equal(0d, 0d, 1d);
        result.ExperimentResult.BanditVersion.Should().Be(8);
    }

    [Fact]
    public void AUserOutsideThatLeafGetsTheCatchAllWeights()
    {
        var result = EvaluateAs(new { id = "u1", plan = "starter" });

        result.Value.ToString().Should().Be("treatment");
        result.ExperimentResult.VariationId.Should().Be(1);
        result.ExperimentResult.LeafId.Should().Be(2);
        result.ExperimentResult.VariationWeights.Should().Equal(0d, 1d, 0d);
    }

    private static FeatureResult EvaluateAs(object attributes)
    {
        var payload = JsonConvert.DeserializeObject<PayloadShape>(ThreeArmPayload);

        using var growthBook = new GrowthBook(new Context(attributes)
        {
            Features = payload.Features,
            ContextualBandits = payload.ContextualBandits
        });

        return growthBook.EvalFeature("bandit-feature");
    }

    private sealed class PayloadShape
    {
        public IDictionary<string, Feature> Features { get; set; }
        public IDictionary<string, ContextualBanditDefinition> ContextualBandits { get; set; }
    }
}
