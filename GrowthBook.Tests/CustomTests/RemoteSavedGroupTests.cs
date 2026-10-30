using System.Collections.Generic;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace GrowthBook.Tests.CustomTests
{
    /// <summary>
    /// Covers the paths remote saved groups take that the spec suite does not reach: experiment conditions,
    /// remote evaluation, and payload pruning.
    /// </summary>
    public class RemoteSavedGroupTests
    {
        private static readonly JObject SavedGroups = JObject.Parse(@"{
            ""grp_vip"": { ""type"": ""remote"", ""attributeKey"": ""account_id"" }
        }");

        private static readonly JObject InVipGroup = JObject.Parse(@"{ ""$savedGroup"": { ""id"": ""grp_vip"" } }");

        [Fact]
        public void AnExperimentConditionSeesTheRemoteGroupIdsFromTheContext()
        {
            var experiment = new Experiment
            {
                Key = "vip-experiment",
                Variations = new JArray(0, 1),
                Condition = InVipGroup
            };

            var member = new GrowthBook(new Context
            {
                Attributes = JObject.FromObject(new { id = "u_1", account_id = "a1" }),
                SavedGroups = SavedGroups,
                RemoteGroupIds = new List<string> { "grp_vip" }
            });

            var unresolved = new GrowthBook(new Context
            {
                Attributes = JObject.FromObject(new { id = "u_1", account_id = "a1" }),
                SavedGroups = SavedGroups
            });

            member.Run(experiment).InExperiment.Should().BeTrue("the experiment's condition is checked against the same groups as feature rules");
            unresolved.Run(experiment).InExperiment.Should().BeFalse("without remote group IDs the user is in no remote group");
        }

        [Fact]
        public void EvaluatingLeavesTheCallersAttributesUntouched()
        {
            var growthBook = new GrowthBook(new Context
            {
                Attributes = JObject.FromObject(new { id = "u_1", account_id = "a1" }),
                SavedGroups = SavedGroups,
                RemoteGroupIds = new List<string> { "grp_vip" },
                Features = new Dictionary<string, Feature>
                {
                    ["flag"] = new Feature
                    {
                        DefaultValue = false,
                        Rules = new List<FeatureRule> { new FeatureRule { Condition = InVipGroup, Force = true } }
                    }
                }
            });

            growthBook.IsOn("flag").Should().BeTrue();
            growthBook.Attributes.ContainsKey(RemoteSavedGroups.RemoteGroupIdsAttribute).Should().BeFalse(
                "the IDs are applied to a copy for evaluation, so the attributes the caller set are not rewritten");
        }

        [Fact]
        public void TheRemoteGroupIdsAreFixedWhenTheInstanceIsCreated()
        {
            var remoteGroupIds = new List<string> { "grp_vip" };
            var growthBook = new GrowthBook(new Context
            {
                Attributes = JObject.FromObject(new { id = "u_1", account_id = "a1" }),
                SavedGroups = SavedGroups,
                RemoteGroupIds = remoteGroupIds,
                Features = new Dictionary<string, Feature>
                {
                    ["flag"] = new Feature
                    {
                        DefaultValue = false,
                        Rules = new List<FeatureRule> { new FeatureRule { Condition = InVipGroup, Force = true } }
                    }
                }
            });

            remoteGroupIds.Clear();

            growthBook.IsOn("flag").Should().BeTrue(
                "the instance keeps its own copy, so a list the caller changes afterwards - from another thread, mid-evaluation - cannot reach it");
        }

        [Fact]
        public void ARemoteEvaluationRequestCarriesTheRemoteGroupIds()
        {
            var request = RemoteEvaluationRequest.FromContext(new Context
            {
                Attributes = JObject.FromObject(new { account_id = "a1" }),
                RemoteGroupIds = new List<string> { "grp_vip" }
            });

            request.Attributes[RemoteSavedGroups.RemoteGroupIdsAttribute].ToObject<string[]>().Should().Equal(
                new[] { "grp_vip" }, "the server evaluates remote groups from the same attribute the SDK reads them from");
        }

        [Fact]
        public void PruningKeepsARemoteReferenceUntilTheGroupIdsAreKnown()
        {
            var unknown = PayloadReducer.PruneCondition(JObject.FromObject(new { account_id = "a1" }), InVipGroup, SavedGroups);

            unknown.Should().BeOfType<JObject>("with the IDs unknown the client has to decide, so the reference stays");
            JToken.DeepEquals(unknown, InVipGroup).Should().BeTrue();

            var known = new JObject { [RemoteSavedGroups.RemoteGroupIdsAttribute] = new JArray("grp_vip") };

            ((bool)PayloadReducer.PruneCondition(known, InVipGroup, SavedGroups)).Should().BeTrue();
        }
    }
}
