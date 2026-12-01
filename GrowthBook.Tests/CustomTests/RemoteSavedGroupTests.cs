using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Evaluation;
using GrowthBook.MultiUser;
using GrowthBook.MultiUser.Configuration;
using GrowthBook.Utilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using NSubstitute;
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
        private static Dictionary<string, Feature> VipFeatures() => new Dictionary<string, Feature>
        {
            ["flag"] = new Feature
            {
                DefaultValue = false,
                Rules = new List<FeatureRule> { new FeatureRule { Condition = InVipGroup, Force = true } }
            }
        };

        private static GrowthBookClient CreateClient(ILoggerFactory loggerFactory = null)
        {
            var repository = Substitute.For<IGrowthBookFeatureRepository>();
            repository
                .GetFeatures(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IDictionary<string, Feature>>(VipFeatures()));

            return new GrowthBookClient(new Options
            {
                ClientKey = "sdk-test",
                LoggerFactory = loggerFactory ?? NullLoggerFactory.Instance,
                FeatureRepository = repository,
                SavedGroups = SavedGroups
            });
        }

        [Fact]
        public async Task TheClientReadsEachUsersRemoteGroupIds()
        {
            using var client = CreateClient();
            await client.InitializeAsync();

            var attributes = JObject.FromObject(new { id = "u_1", account_id = "a1" });
            var withGroupAttribute = (JObject)attributes.DeepClone();
            withGroupAttribute[RemoteSavedGroups.RemoteGroupIdsAttribute] = new JArray("grp_vip");

            client.IsOn("flag", new UserContext { Attributes = attributes, RemoteGroupIds = new List<string> { "grp_vip" } }).Should().BeTrue();
            client.IsOn("flag", new UserContext { Attributes = attributes }).Should().BeFalse();
            client.IsOn("flag", new UserContext { Attributes = withGroupAttribute, RemoteGroupIds = new List<string>() }).Should().BeFalse(
                "the user's remote group IDs win over a __gb_remoteGroupIds attribute");
        }

        [Fact]
        public async Task SetRemoteGroupIdsChangesWhatTheInstanceEvaluates()
        {
            using var growthBook = new GrowthBook(new Context
            {
                Attributes = JObject.FromObject(new { id = "u_1", account_id = "a1" }),
                SavedGroups = SavedGroups,
                Features = VipFeatures(),
                LoggerFactory = NullLoggerFactory.Instance
            });

            growthBook.IsOn("flag").Should().BeFalse();

            var remoteGroupIds = new List<string> { "grp_vip" };
            await growthBook.SetRemoteGroupIds(remoteGroupIds);
            remoteGroupIds.Clear();

            growthBook.IsOn("flag").Should().BeTrue("the instance keeps its own copy of the IDs");

            await growthBook.SetRemoteGroupIds(null);

            growthBook.IsOn("flag").Should().BeFalse();
        }

        [Fact]
        public async Task SetRemoteGroupIdsEvaluatesRemotelyAgain()
        {
            var repository = Substitute.For<IGrowthBookFeatureRepository>();
            repository
                .GetFeaturesWithContext(Arg.Any<Context>(), Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
                .Returns(Task.FromResult<IDictionary<string, Feature>>(VipFeatures()));

            using var growthBook = new GrowthBook(new Context
            {
                RemoteEval = true,
                ClientKey = "test-key",
                ApiHost = "https://api.example.com",
                Attributes = JObject.FromObject(new { id = "u_1", account_id = "a1" }),
                FeatureRepository = repository,
                LoggerFactory = NullLoggerFactory.Instance
            });

            await growthBook.SetRemoteGroupIds(new[] { "grp_vip" });

            await repository.Received(1).GetFeaturesWithContext(
                Arg.Is<Context>(x => x.RemoteGroupIds != null && x.RemoteGroupIds.Contains("grp_vip")),
                Arg.Any<GrowthBookRetrievalOptions>(),
                Arg.Any<CancellationToken?>());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("id")]
        public void TheRemoteEvaluationCacheKeyDependsOnTheRemoteGroupIds(string cacheKeyAttribute)
        {
            string KeyFor(params string[] remoteGroupIds) => RemoteEvaluationUtilities.GenerateCacheKey(new Context
            {
                RemoteEval = true,
                ApiHost = "https://api.example.com",
                ClientKey = "test-key",
                Attributes = JObject.FromObject(new { id = "u_1", account_id = "a1" }),
                CacheKeyAttributes = cacheKeyAttribute == null ? null : new[] { cacheKeyAttribute },
                RemoteGroupIds = remoteGroupIds
            });

            new[] { KeyFor(null), KeyFor(), KeyFor("grp_vip") }.Should().OnlyHaveUniqueItems(
                "the server answers differently for each, even when the cache key attributes leave the IDs out");
        }

        [Fact]
        public void MissingRemoteGroupIdsAreLoggedOnce()
        {
            var log = new List<string>();
            using var loggerFactory = new CapturingLoggerFactory(log);

            using (var unresolved = new GrowthBook(new Context
            {
                Attributes = JObject.FromObject(new { id = "u_1", account_id = "a1" }),
                SavedGroups = SavedGroups,
                Features = VipFeatures(),
                LoggerFactory = loggerFactory
            }))
            {
                unresolved.IsOn("flag");
                unresolved.IsOn("flag");
            }

            using (var resolved = new GrowthBook(new Context
            {
                Attributes = JObject.FromObject(new { id = "u_1", account_id = "a1" }),
                SavedGroups = SavedGroups,
                RemoteGroupIds = new List<string>(),
                Features = VipFeatures(),
                LoggerFactory = loggerFactory
            }))
            {
                resolved.IsOn("flag");
            }

            using (var noRemoteGroups = new GrowthBook(new Context
            {
                Attributes = JObject.FromObject(new { id = "u_1" }),
                SavedGroups = JObject.Parse(@"{ ""grp_list"": { ""type"": ""list"", ""attributeKey"": ""id"", ""values"": [""u_1""] } }"),
                Features = VipFeatures(),
                LoggerFactory = loggerFactory
            }))
            {
                noRemoteGroups.IsOn("flag");
            }

            log.FindAll(x => x.Contains("no remote group IDs")).Should().ContainSingle();
        }

        [Fact]
        public async Task TheClientLogsMissingRemoteGroupIdsOnce()
        {
            var log = new List<string>();
            using var loggerFactory = new CapturingLoggerFactory(log);
            using var client = CreateClient(loggerFactory);
            await client.InitializeAsync();

            var attributes = JObject.FromObject(new { id = "u_1", account_id = "a1" });
            client.IsOn("flag", new UserContext { Attributes = attributes, RemoteGroupIds = new List<string> { "grp_vip" } });
            client.IsOn("flag", new UserContext { Attributes = attributes });
            client.IsOn("flag", new UserContext { Attributes = attributes });

            log.FindAll(x => x.Contains("no remote group IDs")).Should().ContainSingle();
        }

        [Fact]
        public async Task TheClientDoesNotWarnWhenTheGlobalAttributesCarryTheIds()
        {
            var log = new List<string>();
            using var loggerFactory = new CapturingLoggerFactory(log);
            var repository = Substitute.For<IGrowthBookFeatureRepository>();
            repository
                .GetFeatures(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IDictionary<string, Feature>>(VipFeatures()));

            using var client = new GrowthBookClient(new Options
            {
                ClientKey = "sdk-test",
                LoggerFactory = loggerFactory,
                FeatureRepository = repository,
                SavedGroups = SavedGroups,
                GlobalAttributes = new JObject { [RemoteSavedGroups.RemoteGroupIdsAttribute] = new JArray("grp_vip") }
            });
            await client.InitializeAsync();

            client.IsOn("flag", new UserContext { Attributes = JObject.FromObject(new { id = "u_1", account_id = "a1" }) }).Should().BeTrue();
            log.FindAll(x => x.Contains("no remote group IDs")).Should().BeEmpty("evaluation sees the IDs, so the warning must too");
        }

        private sealed class CapturingLoggerFactory : ILoggerFactory, ILoggerProvider
        {
            private readonly List<string> _messages;

            public CapturingLoggerFactory(List<string> messages) => _messages = messages;

            public ILogger CreateLogger(string categoryName) => new CapturingLogger(_messages);

            public void AddProvider(ILoggerProvider provider) { }

            public void Dispose() { }

            private sealed class CapturingLogger : ILogger
            {
                private readonly List<string> _messages;

                public CapturingLogger(List<string> messages) => _messages = messages;

                public IDisposable BeginScope<TState>(TState state) => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
                {
                    lock (_messages)
                    {
                        _messages.Add(formatter(state, exception));
                    }
                }
            }
        }
    }
}
