using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Evaluation;
using GrowthBook.MultiUser;
using GrowthBook.MultiUser.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace GrowthBook.Tests.CustomTests;

/// <summary>
/// Forced feature values, as <c>forcedFeatureValues</c> in the JavaScript SDK: a forced feature is not evaluated,
/// it resolves to the given value with the <c>override</c> source.
/// </summary>
public class ForcedFeaturesTests
{
    private static Dictionary<string, Feature> Features() => new Dictionary<string, Feature>
    {
        ["banner"] = new Feature
        {
            DefaultValue = "default",
            Rules = new List<FeatureRule> { new FeatureRule { Force = "from-rule" } }
        },
        ["gated"] = new Feature
        {
            DefaultValue = "closed",
            Rules = new List<FeatureRule>
            {
                new FeatureRule
                {
                    Force = "open",
                    ParentConditions = new List<ParentCondition>
                    {
                        new ParentCondition { Id = "banner", Condition = JObject.Parse(@"{""value"": ""forced""}") }
                    }
                }
            }
        }
    };

    private static GrowthBook Create(IDictionary<string, JToken> forced = null) => new GrowthBook(new Context
    {
        Enabled = true,
        Attributes = new JObject { ["id"] = "u1" },
        Features = Features(),
        ForcedFeatureValues = forced,
        LoggerFactory = NullLoggerFactory.Instance
    });

    [Fact]
    public void AForcedFeatureResolvesToItsValueWithTheOverrideSource()
    {
        using var gb = Create(new Dictionary<string, JToken> { ["banner"] = "forced" });

        var result = gb.EvalFeature("banner");

        result.Value.ToString().Should().Be("forced");
        result.Source.Should().Be(FeatureResult.SourceId.Override);
        gb.GetFeatureValue("banner", "fallback").Should().Be("forced");
    }

    [Fact]
    public void AFeatureThePayloadDoesNotDefineCanStillBeForced()
    {
        using var gb = Create(new Dictionary<string, JToken> { ["not-in-payload"] = true });

        gb.IsOn("not-in-payload").Should().BeTrue();
        gb.EvalFeature("not-in-payload").Source.Should().Be(FeatureResult.SourceId.Override);
    }

    [Fact]
    public void FeaturesThatAreNotForcedAreEvaluatedAsBefore()
    {
        using var gb = Create(new Dictionary<string, JToken> { ["other"] = true });

        var result = gb.EvalFeature("banner");

        result.Value.ToString().Should().Be("from-rule");
        result.Source.Should().Be(FeatureResult.SourceId.Force);
    }

    [Fact]
    public void AFeatureForcedToNullIsOffAndStillAnOverride()
    {
        using var gb = Create(new Dictionary<string, JToken> { ["banner"] = null });

        var result = gb.EvalFeature("banner");

        result.On.Should().BeFalse();
        result.Source.Should().Be(FeatureResult.SourceId.Override);
    }

    [Fact]
    public void APrerequisiteSeesTheForcedValue()
    {
        using var gb = Create();

        gb.EvalFeature("gated").Value.ToString().Should().Be("closed", "the parent resolves to its rule's value");

        gb.SetForcedFeatures(new Dictionary<string, JToken> { ["banner"] = "forced" });

        gb.EvalFeature("gated").Value.ToString().Should().Be("open", "the parent is forced to the value the rule asks for");
    }

    [Fact]
    public void SetForcedFeaturesReplacesWhatWasForced()
    {
        using var gb = Create(new Dictionary<string, JToken> { ["banner"] = "first" });

        gb.SetForcedFeatures(new Dictionary<string, JToken> { ["banner"] = "second" });
        gb.EvalFeature("banner").Value.ToString().Should().Be("second");
        gb.GetForcedFeatures().Should().ContainKey("banner");

        gb.SetForcedFeatures(null);
        gb.EvalFeature("banner").Source.Should().Be(FeatureResult.SourceId.Force);
        gb.GetForcedFeatures().Should().BeEmpty();
    }

    [Fact]
    public void ChangingWhatWasPassedInAfterwardsDoesNotChangeTheOverride()
    {
        var limits = JObject.Parse(@"{""max"": 5}");
        var forced = new Dictionary<string, JToken> { ["limits"] = limits };

        using var gb = Create();
        gb.SetForcedFeatures(forced);

        limits["max"] = 99;
        forced["banner"] = "added-later";

        gb.EvalFeature("limits").Value["max"].Value<int>().Should().Be(5);
        gb.EvalFeature("banner").Source.Should().Be(FeatureResult.SourceId.Force);
    }

    [Fact]
    public void ChangingTheContextsValuesAfterwardsDoesNotChangeTheOverride()
    {
        var limits = JObject.Parse(@"{""max"": 5}");
        var forced = new Dictionary<string, JToken> { ["limits"] = limits };

        using var gb = Create(forced);

        limits["max"] = 99;
        forced["banner"] = "added-later";

        gb.EvalFeature("limits").Value["max"].Value<int>().Should().Be(5);
        gb.EvalFeature("banner").Source.Should().Be(FeatureResult.SourceId.Force);
    }

    [Fact]
    public void ChangingWhatGetForcedFeaturesReturnedDoesNotChangeTheOverride()
    {
        using var gb = Create(new Dictionary<string, JToken> { ["limits"] = JObject.Parse(@"{""max"": 5}") });

        var returned = gb.GetForcedFeatures();
        returned["limits"]["max"] = 99;
        returned["banner"] = "added-later";

        gb.EvalFeature("limits").Value["max"].Value<int>().Should().Be(5);
        gb.EvalFeature("banner").Source.Should().Be(FeatureResult.SourceId.Force);
    }

    [Fact]
    public void ACloneOfTheContextHasItsOwnCopyOfTheForcedValues()
    {
        var context = new Context
        {
            ForcedFeatureValues = new Dictionary<string, JToken> { ["banner"] = "forced", ["limits"] = JObject.Parse(@"{""max"":5}") }
        };

        var clone = context.Clone();
        clone.ForcedFeatureValues.Should().HaveCount(2);
        clone.ForcedFeatureValues["banner"].ToString().Should().Be("forced");
        clone.ForcedFeatureValues["limits"]["max"].Value<int>().Should().Be(5);

        clone.ForcedFeatureValues["banner"] = "changed";
        clone.ForcedFeatureValues["extra"] = true;
        clone.ForcedFeatureValues["limits"]["max"] = 9;

        context.ForcedFeatureValues.Should().HaveCount(2);
        context.ForcedFeatureValues["banner"].ToString().Should().Be("forced");
        context.ForcedFeatureValues["limits"]["max"].Value<int>().Should().Be(5);
    }

    [Fact]
    public void TheObsoleteForcedFeaturesKeepsItsTypeAndForcesNothing()
    {
        var old = new Dictionary<string, Feature> { ["banner"] = new Feature { DefaultValue = "old" } };
#pragma warning disable CS0618
        var context = new Context
        {
            Enabled = true,
            Attributes = new JObject { ["id"] = "u1" },
            Features = Features(),
            ForcedFeatures = old,
            LoggerFactory = NullLoggerFactory.Instance
        };
        context.Clone().ForcedFeatures.Should().BeSameAs(old);
#pragma warning restore CS0618

        using var gb = new GrowthBook(context);

        gb.EvalFeature("banner").Value.ToString().Should().Be("from-rule");
        gb.GetForcedFeatures().Should().BeEmpty();
        RemoteEvaluationRequest.FromContext(context).ForcedFeatures.Should().BeEmpty();
    }

    [Fact]
    public async Task TheClientForcesFeaturesForEveryoneAndAUsersOwnValueWins()
    {
        var repository = Substitute.For<IGrowthBookFeatureRepository>();
        repository
            .GetFeatures(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IDictionary<string, Feature>>(Features()));

        using var client = new GrowthBookClient(new Options
        {
            ClientKey = "sdk-test",
            LoggerFactory = NullLoggerFactory.Instance,
            FeatureRepository = repository,
            GlobalForcedFeatureValues = new Dictionary<string, JToken> { ["banner"] = "for-everyone" }
        });

        await client.InitializeAsync();

        var plainUser = new UserContext { Attributes = new JObject { ["id"] = "u1" } };
        var overridingUser = new UserContext
        {
            Attributes = new JObject { ["id"] = "u2" },
            ForcedFeatureValues = new Dictionary<string, JToken> { ["banner"] = "for-this-user" }
        };

        var global = client.EvalFeature("banner", plainUser);
        global.Value.ToString().Should().Be("for-everyone");
        global.Source.Should().Be(FeatureResult.SourceId.Override);

        client.EvalFeature("banner", overridingUser).Value.ToString().Should().Be("for-this-user");

        client.SetGlobalForcedFeatures(null);

        client.EvalFeature("banner", plainUser).Source.Should().Be(FeatureResult.SourceId.Force);
    }

    [Fact]
    public async Task ChangingWhatWasPassedToTheClientAfterwardsDoesNotChangeTheOverride()
    {
        var repository = Substitute.For<IGrowthBookFeatureRepository>();
        repository
            .GetFeatures(Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IDictionary<string, Feature>>(Features()));

        using var client = new GrowthBookClient(new Options
        {
            ClientKey = "sdk-test",
            LoggerFactory = NullLoggerFactory.Instance,
            FeatureRepository = repository
        });

        await client.InitializeAsync();

        var limits = JObject.Parse(@"{""max"": 5}");
        var forced = new Dictionary<string, JToken> { ["limits"] = limits };
        client.SetGlobalForcedFeatures(forced);

        limits["max"] = 99;
        forced["banner"] = "added-later";

        var user = new UserContext { Attributes = new JObject { ["id"] = "u1" } };
        client.EvalFeature("limits", user).Value["max"].Value<int>().Should().Be(5);
        client.EvalFeature("banner", user).Source.Should().Be(FeatureResult.SourceId.Force);
    }

    /// <summary>
    /// The server can only apply forced values that reach the request. They used to be left out of the state a
    /// remote evaluation is made from, so the request always carried an empty list.
    /// </summary>
    [Fact]
    public async Task ForcedFeaturesReachTheRemoteEvaluationRequest()
    {
        var repository = Substitute.For<IGrowthBookFeatureRepository>();
        repository
            .GetFeaturesWithContext(Arg.Any<Context>(), Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult<IDictionary<string, Feature>>(Features()));

        using var gb = new GrowthBook(new Context
        {
            RemoteEval = true,
            ClientKey = "test-key",
            ApiHost = "https://api.example.com",
            ForcedFeatureValues = new Dictionary<string, JToken> { ["dark-mode"] = true },
            FeatureRepository = repository,
            LoggerFactory = NullLoggerFactory.Instance
        });

        await gb.LoadFeaturesWithResult();

        await repository.Received(1).GetFeaturesWithContext(
            Arg.Is<Context>(x => x.ForcedFeatureValues.ContainsKey("dark-mode") && x.ForcedFeatureValues["dark-mode"].Value<bool>()),
            Arg.Any<GrowthBookRetrievalOptions>(),
            Arg.Any<CancellationToken?>());
    }

    [Fact]
    public async Task ChangingTheForcedValuesEvaluatesRemotelyAgain()
    {
        var repository = Substitute.For<IGrowthBookFeatureRepository>();
        repository
            .GetFeaturesWithContext(Arg.Any<Context>(), Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(call => Task.FromResult(EvaluatedByTheServer(call.Arg<Context>())));

        using var gb = new GrowthBook(new Context
        {
            RemoteEval = true,
            ClientKey = "test-key",
            ApiHost = "https://api.example.com",
            Attributes = new JObject { ["id"] = "u1" },
            FeatureRepository = repository,
            LoggerFactory = NullLoggerFactory.Instance
        });

        await gb.LoadFeaturesWithResult();
        gb.GetFeatureValue("gated", "").Should().Be("closed");

        await gb.SetForcedFeatures(new Dictionary<string, JToken> { ["banner"] = "forced" });
        gb.GetFeatureValue("gated", "").Should().Be("open", "the server evaluated the prerequisite with the forced value");

        await gb.SetForcedFeatures(null);
        gb.GetFeatureValue("gated", "").Should().Be("closed");
        gb.GetFeatureValue("banner", "").Should().Be("from-rule", "the server no longer forces it either");
    }

    [Fact]
    public async Task SetForcedFeaturesFinishesOnceTheServerHasAnswered()
    {
        var answer = new TaskCompletionSource<IDictionary<string, Feature>>(TaskCreationOptions.RunContinuationsAsynchronously);
        Context sent = null;
        var repository = Substitute.For<IGrowthBookFeatureRepository>();
        repository
            .GetFeaturesWithContext(Arg.Any<Context>(), Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(call =>
            {
                sent = call.Arg<Context>();
                return answer.Task;
            });

        using var gb = new GrowthBook(new Context
        {
            RemoteEval = true,
            ClientKey = "test-key",
            ApiHost = "https://api.example.com",
            Attributes = new JObject { ["id"] = "u1" },
            FeatureRepository = repository,
            LoggerFactory = NullLoggerFactory.Instance
        });

        var setting = gb.SetForcedFeatures(new Dictionary<string, JToken> { ["banner"] = "forced" });

        setting.IsCompleted.Should().BeFalse("the server has not answered yet");

        answer.SetResult(EvaluatedByTheServer(sent));
        await setting;

        gb.GetFeatureValue("gated", "").Should().Be("open");
    }

    [Fact]
    public async Task AnOlderAnswerDoesNotRestoreAClearedOverride()
    {
        var answers = new List<(Context Sent, TaskCompletionSource<IDictionary<string, Feature>> Answer)>();
        using var gb = EvaluatedRemotely(answers);

        var setting = gb.SetForcedFeatures(new Dictionary<string, JToken> { ["banner"] = "forced" });
        var clearing = gb.SetForcedFeatures(null);
        answers.Should().HaveCount(2);

        answers[1].Answer.SetResult(EvaluatedByTheServer(answers[1].Sent));
        await clearing;
        answers[0].Answer.SetResult(EvaluatedByTheServer(answers[0].Sent));
        await setting;

        gb.GetFeatureValue("gated", "").Should().Be("closed", "the answer for the override came after the one for clearing it");
        gb.GetFeatureValue("banner", "").Should().Be("from-rule");
    }

    [Fact]
    public async Task AnOlderLoadDoesNotRestoreAClearedOverride()
    {
        var answers = new List<(Context Sent, TaskCompletionSource<IDictionary<string, Feature>> Answer)>();
        using var gb = EvaluatedRemotely(answers, new Dictionary<string, JToken> { ["banner"] = "forced" });

        var loading = gb.LoadFeaturesWithResult();
        var clearing = gb.SetForcedFeatures(null);
        answers.Should().HaveCount(2);

        answers[1].Answer.SetResult(EvaluatedByTheServer(answers[1].Sent));
        await clearing;
        answers[0].Answer.SetResult(EvaluatedByTheServer(answers[0].Sent));
        var loaded = await loading;

        loaded.Success.Should().BeTrue();
        gb.GetFeatureValue("gated", "").Should().Be("closed", "the load was answered after the override was cleared");
        gb.GetFeatureValue("banner", "").Should().Be("from-rule");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewerEvaluationThatFailsDoesNotHoldBackAnOlderAnswer(bool cancelled)
    {
        var answers = new List<(Context Sent, TaskCompletionSource<IDictionary<string, Feature>> Answer)>();
        using var gb = EvaluatedRemotely(answers, new Dictionary<string, JToken> { ["banner"] = "forced" });

        var firstLoad = gb.LoadFeaturesWithResult();
        answers[0].Answer.SetResult(EvaluatedByTheServer(answers[0].Sent));
        await firstLoad;
        gb.GetFeatureValue("gated", "").Should().Be("open");

        var clearing = gb.SetForcedFeatures(null);
        var secondLoad = gb.LoadFeaturesWithResult();
        answers.Should().HaveCount(3);

        if (cancelled)
        {
            answers[2].Answer.SetCanceled();
        }
        else
        {
            answers[2].Answer.SetException(new HttpRequestException("the server is unavailable"));
        }

        await secondLoad;
        answers[1].Answer.SetResult(EvaluatedByTheServer(answers[1].Sent));
        await clearing;

        gb.GetFeatureValue("gated", "").Should().Be("closed", "nothing newer was installed");
    }

    private static GrowthBook EvaluatedRemotely(
        List<(Context Sent, TaskCompletionSource<IDictionary<string, Feature>> Answer)> answers,
        IDictionary<string, JToken> forced = null)
    {
        var repository = Substitute.For<IGrowthBookFeatureRepository>();
        repository
            .GetFeaturesWithContext(Arg.Any<Context>(), Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(call =>
            {
                var answer = new TaskCompletionSource<IDictionary<string, Feature>>(TaskCreationOptions.RunContinuationsAsynchronously);
                answers.Add((call.Arg<Context>(), answer));
                return answer.Task;
            });

        return new GrowthBook(new Context
        {
            RemoteEval = true,
            ClientKey = "test-key",
            ApiHost = "https://api.example.com",
            Attributes = new JObject { ["id"] = "u1" },
            ForcedFeatureValues = forced,
            FeatureRepository = repository,
            LoggerFactory = NullLoggerFactory.Instance
        });
    }

    [Fact]
    public async Task WithoutRemoteEvaluationSetForcedFeaturesFetchesNothing()
    {
        var repository = Substitute.For<IGrowthBookFeatureRepository>();

        using var gb = new GrowthBook(new Context
        {
            Attributes = new JObject { ["id"] = "u1" },
            Features = Features(),
            FeatureRepository = repository,
            LoggerFactory = NullLoggerFactory.Instance
        });

        await gb.SetForcedFeatures(new Dictionary<string, JToken> { ["banner"] = "forced" });

        repository.ReceivedCalls().Should().BeEmpty();
        gb.EvalFeature("gated").Value.ToString().Should().Be("open");
    }

    private static IDictionary<string, Feature> EvaluatedByTheServer(Context context)
    {
        var bannerForced = context.ForcedFeatureValues != null
            && context.ForcedFeatureValues.TryGetValue("banner", out var banner)
            && banner?.ToString() == "forced";

        return new Dictionary<string, Feature>
        {
            ["banner"] = new Feature { DefaultValue = bannerForced ? "forced" : "from-rule" },
            ["gated"] = new Feature { DefaultValue = bannerForced ? "open" : "closed" }
        };
    }

    /// <summary>
    /// The endpoint takes pairs of key and value, as <c>Array.from(getForcedFeatures().entries())</c> in the
    /// JavaScript SDK. Every JSON type has to arrive as the second item of its pair, null included: forcing a
    /// feature to null is an override, not the absence of one.
    /// </summary>
    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("3.5")]
    [InlineData("\"hello\"")]
    [InlineData("{\"max\":5,\"nested\":{\"deep\":true}}")]
    [InlineData("[1,2,3]")]
    public void TheRequestCarriesEachForcedValueAsTheSecondItemOfItsPair(string valueJson)
    {
        var context = new Context
        {
            ForcedFeatureValues = new Dictionary<string, JToken> { ["dark-mode"] = JToken.Parse(valueJson) }
        };

        var json = JsonConvert.SerializeObject(RemoteEvaluationRequest.FromContext(context));

        json.Should().Contain($"\"forcedFeatures\":[[\"dark-mode\",{valueJson}]]");
    }

    [Fact]
    public void AFeatureForcedToANullReferenceIsStillSentAsNull()
    {
        var context = new Context { ForcedFeatureValues = new Dictionary<string, JToken> { ["dark-mode"] = null } };

        var json = JsonConvert.SerializeObject(RemoteEvaluationRequest.FromContext(context));

        json.Should().Contain("\"forcedFeatures\":[[\"dark-mode\",null]]");
    }
}
