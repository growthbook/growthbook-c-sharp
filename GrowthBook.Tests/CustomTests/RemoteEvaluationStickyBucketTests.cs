using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Api;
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
    public async Task AnOlderAnswerThatIsNotInstalledLoadsNoDocuments()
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
    public async Task ACacheReadMadeInPlaceOfARemoteEvaluationKeepsAReturningUsersVariation()
    {
        var repository = Substitute.For<IGrowthBookFeatureRepository, IRemoteEvaluationCapability>();
        ((IRemoteEvaluationCapability)repository).CanEvaluateRemotely.Returns(false);
        repository.GetFeaturesWithContext(Arg.Any<Context>(), Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
            .Returns(Task.FromResult<IDictionary<string, Feature>>(Features()));

        using var growthBook = new GrowthBook(new Context
        {
            RemoteEval = true,
            ClientKey = "sdk-test",
            ApiHost = "https://api.example.com",
            Attributes = new JObject { ["id"] = "user-1" },
            StickyBucketService = StoredAssignment(),
            FeatureRepository = repository,
            LoggerFactory = NullLoggerFactory.Instance
        });

        await growthBook.SetRemoteGroupIds(new[] { "grp_1" });

        growthBook.GetFeatureValue("feature", -2).Should().Be(0,
            "the repository cannot evaluate remotely, so it read the cache instead, and those features need the stored assignment just the same");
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
