using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace GrowthBook.Tests.CustomTests;

/// <summary>
/// A remote evaluation installs its features through the ordering that keeps an older answer from replacing a newer
/// one, so the sticky bucket documents have to be loaded after that install, and only when it happened.
/// </summary>
public class RemoteEvaluationStickyBucketTests
{
    [Fact]
    public async Task ALoadAnsweredByARemoteEvaluationKeepsAReturningUsersVariation()
    {
        var (growthBook, answers) = Create(StoredAssignment());

        using (growthBook)
        {
            var loading = growthBook.LoadFeaturesWithResult();
            answers[0].SetResult(Features());
            await loading;

            growthBook.GetFeatureValue("feature", -1).Should().Be(0,
                "the user was assigned variation 0 before, and the weights alone would now give 1");
        }
    }

    [Fact]
    public async Task ARemoteEvaluationTriggeredByAChangeKeepsAReturningUsersVariation()
    {
        var (growthBook, answers) = Create(StoredAssignment());

        using (growthBook)
        {
            var setting = growthBook.SetRemoteGroupIds(new[] { "grp_1" });
            answers[0].SetResult(Features());
            await setting;

            growthBook.GetFeatureValue("feature", -1).Should().Be(0);
        }
    }

    [Fact]
    public async Task AnAnswerForAStateSinceChangedLoadsNoDocuments()
    {
        var service = Substitute.For<IStickyBucketService>();
        service.GetAllAssignments(Arg.Any<IEnumerable<string>>()).Returns(new Dictionary<string, StickyAssignmentsDocument>());
        var (growthBook, answers) = Create(service);

        using (growthBook)
        {
            var first = growthBook.SetRemoteGroupIds(new[] { "grp_1" });
            var second = growthBook.SetRemoteGroupIds(new[] { "grp_2" });

            answers[1].SetResult(Features());
            await second;
            service.ClearReceivedCalls();

            answers[0].SetResult(Features());
            await first;

            service.DidNotReceive().GetAllAssignments(Arg.Any<IEnumerable<string>>());
        }
    }

    [Fact]
    public async Task AnOlderAnswerForTheSameStateLoadsNoDocuments()
    {
        var service = Substitute.For<IStickyBucketService>();
        service.GetAllAssignments(Arg.Any<IEnumerable<string>>()).Returns(new Dictionary<string, StickyAssignmentsDocument>());
        var (growthBook, answers) = Create(service);

        using (growthBook)
        {
            var first = growthBook.LoadFeaturesWithResult();
            var second = growthBook.LoadFeaturesWithResult();

            answers.Should().HaveCount(2, "each load asks for its own evaluation of the same state");

            answers[1].SetResult(Features());
            await second;
            service.ClearReceivedCalls();

            answers[0].SetResult(Features());
            await first;

            service.DidNotReceive().GetAllAssignments(Arg.Any<IEnumerable<string>>());
        }
    }

    [Fact]
    public async Task ALoadOvertakenByAChangeReturnsOnlyOnceTheChangesStickyBucketsAreLoaded()
    {
        var service = new GatedStickyBucketService();
        service.Inner.SaveAssignments(new StickyAssignmentsDocument("id", "user-1", new Dictionary<string, string> { ["exp__0"] = "0" }));
        var (growthBook, answers) = Create(service);

        using (growthBook)
        {
            var loading = growthBook.LoadFeaturesWithResult();
            var changing = growthBook.SetRemoteGroupIds(new[] { "grp_1" });

            service.Gate.Reset();
            answers[0].SetResult(Features());
            answers[1].SetResult(Features());
            service.Entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();

            var returnedEarly = await Task.WhenAny(loading, Task.Delay(500)) == loading;
            var valueSeen = returnedEarly ? growthBook.GetFeatureValue("feature", -2) : (int?)null;

            service.Gate.Set();
            await changing;
            await loading;

            returnedEarly.Should().BeFalse(
                "the load would hand back features whose sticky buckets are not loaded yet, so the next evaluation would bucket the user afresh (it saw " + valueSeen + ")");
            growthBook.GetFeatureValue("feature", -2).Should().Be(0);
        }
    }

    private sealed class GatedStickyBucketService : IStickyBucketService
    {
        public InMemoryStickyBucketService Inner { get; } = new InMemoryStickyBucketService();
        public ManualResetEventSlim Gate { get; } = new ManualResetEventSlim(true);
        public ManualResetEventSlim Entered { get; } = new ManualResetEventSlim(false);

        public StickyAssignmentsDocument GetAssignments(string attributeName, string attributeValue) => Inner.GetAssignments(attributeName, attributeValue);

        public void SaveAssignments(StickyAssignmentsDocument document) => Inner.SaveAssignments(document);

        public IDictionary<string, StickyAssignmentsDocument> GetAllAssignments(IEnumerable<string> attributes)
        {
            Entered.Set();
            Gate.Wait(TimeSpan.FromSeconds(10));

            return Inner.GetAllAssignments(attributes);
        }
    }

    private static Dictionary<string, Feature> Features() => new Dictionary<string, Feature>
    {
        ["feature"] = new Feature
        {
            DefaultValue = JToken.FromObject(-1),
            Rules = new List<FeatureRule>
            {
                new FeatureRule
                {
                    Key = "exp",
                    Variations = new JArray(0, 1),
                    Weights = new List<double> { 0, 1 },
                    Coverage = 1,
                    HashAttribute = "id",
                    Meta = new List<VariationMeta> { new VariationMeta { Key = "0" }, new VariationMeta { Key = "1" } }
                }
            }
        }
    };

    private static InMemoryStickyBucketService StoredAssignment()
    {
        var service = new InMemoryStickyBucketService();
        service.SaveAssignments(new StickyAssignmentsDocument("id", "user-1", new Dictionary<string, string> { ["exp__0"] = "0" }));

        return service;
    }

    private static (GrowthBook GrowthBook, List<TaskCompletionSource<IDictionary<string, Feature>>> Answers) Create(IStickyBucketService service)
    {
        var answers = new List<TaskCompletionSource<IDictionary<string, Feature>>>();
        var repository = Substitute.For<IGrowthBookFeatureRepository>();

        repository.GetFeaturesWithContext(Arg.Any<Context>(), Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(_ =>
            {
                var answer = new TaskCompletionSource<IDictionary<string, Feature>>(TaskCreationOptions.RunContinuationsAsynchronously);
                answers.Add(answer);

                return answer.Task;
            });

        var growthBook = new GrowthBook(new Context
        {
            RemoteEval = true,
            ClientKey = "sdk-test",
            ApiHost = "https://api.example.com",
            Attributes = new JObject { ["id"] = "user-1" },
            StickyBucketService = service,
            FeatureRepository = repository,
            LoggerFactory = NullLoggerFactory.Instance
        });

        return (growthBook, answers);
    }
}
