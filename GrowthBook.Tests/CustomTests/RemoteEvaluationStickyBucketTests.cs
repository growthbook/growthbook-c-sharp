using System;
using System.Collections.Concurrent;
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

    [Fact]
    public async Task AnOlderAnswerForTheSameStateReturnsOnlyOnceTheNewerAnswersStickyBucketsAreLoaded()
    {
        var service = new GatedStickyBucketService();
        service.Inner.SaveAssignments(new StickyAssignmentsDocument("id", "user-1", new Dictionary<string, string> { ["exp__0"] = "0" }));
        var (growthBook, answers) = Create(service);

        using (growthBook)
        {
            var first = growthBook.LoadFeaturesWithResult();
            var second = growthBook.LoadFeaturesWithResult();

            service.Gate.Reset();
            answers[1].SetResult(Features());
            service.Entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            answers[0].SetResult(Features());

            var returnedEarly = await Task.WhenAny(first, Task.Delay(500)) == first;
            var valueSeen = returnedEarly ? growthBook.GetFeatureValue("feature", -2) : (int?)null;

            service.Gate.Set();
            await second;
            await first;

            returnedEarly.Should().BeFalse(
                "the load would hand back features whose sticky buckets are not loaded yet (it saw " + valueSeen + ")");
            growthBook.GetFeatureValue("feature", -2).Should().Be(0);
        }
    }

    [Fact]
    public async Task ALoadWaitingForAnotherAnswersStickyBucketsCanBeCancelled()
    {
        var service = new GatedStickyBucketService();
        var (growthBook, answers) = Create(service);

        using (growthBook)
        using (var cancellation = new CancellationTokenSource())
        {
            var impatient = growthBook.LoadFeaturesWithResult(cancellationToken: cancellation.Token);
            var second = growthBook.LoadFeaturesWithResult();

            service.Gate.Reset();
            answers[1].SetResult(Features());
            service.Entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            answers[0].SetResult(Features());
            (await Task.WhenAny(impatient, Task.Delay(500))).Should().NotBe(impatient, "the load waits for the other answer's sticky buckets");
            cancellation.Cancel();

            var result = await impatient.WaitAsync(TimeSpan.FromSeconds(5));

            service.Gate.Set();
            await second;

            result.Exception.Should().BeAssignableTo<OperationCanceledException>();
        }
    }

    [Fact]
    public async Task ALoadWhoseChangeFailedReturnsOnlyOnceTheInstalledAnswersStickyBucketsAreLoaded()
    {
        var service = new GatedStickyBucketService();
        service.Inner.SaveAssignments(new StickyAssignmentsDocument("id", "user-1", new Dictionary<string, string> { ["exp__0"] = "0" }));
        var (growthBook, answers) = Create(service);

        using (growthBook)
        {
            var overtaken = growthBook.LoadFeaturesWithResult();
            var changing = growthBook.SetRemoteGroupIds(new[] { "grp_1" });
            var current = growthBook.LoadFeaturesWithResult();

            service.Gate.Reset();
            answers[2].SetResult(Features());
            service.Entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            answers[0].SetResult(Features());
            answers[1].SetException(new InvalidOperationException("The change's own request failed"));

            var returnedEarly = await Task.WhenAny(overtaken, Task.Delay(500)) == overtaken;
            var valueSeen = returnedEarly ? growthBook.GetFeatureValue("feature", -2) : (int?)null;
            var changeReturnedEarly = changing.IsCompleted;

            service.Gate.Set();
            await current;
            await changing;
            (await overtaken).Success.Should().BeTrue();

            returnedEarly.Should().BeFalse(
                "the load would hand back features whose sticky buckets are not loaded yet (it saw " + valueSeen + ")");
            changeReturnedEarly.Should().BeFalse("the change would hand back the same features while their sticky buckets are still loading");
            growthBook.GetFeatureValue("feature", -2).Should().Be(0);
        }
    }

    [Fact]
    public async Task AWaitingLoadIsNotHeldUpByTheStickyBucketsOfAnAnswerSinceReplaced()
    {
        var service = new GatedPerCallStickyBucketService();
        service.Inner.SaveAssignments(new StickyAssignmentsDocument("id", "user-1", new Dictionary<string, string> { ["exp__0"] = "0" }));
        var (growthBook, answers) = Create(service);

        using (growthBook)
        {
            var older = growthBook.LoadFeaturesWithResult();
            var replaced = growthBook.LoadFeaturesWithResult();
            var newest = growthBook.LoadFeaturesWithResult();

            answers[1].SetResult(Features());
            service.WaitUntilEntered(1);
            answers[0].SetResult(Features());
            (await Task.WhenAny(older, Task.Delay(500))).Should().NotBe(older, "the load waits for the installed answer's sticky buckets");
            service.Gate(1).Set();
            answers[2].SetResult(Features());

            var waiting = Task.WhenAll(older, newest);
            var returned = await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(5))) == waiting;
            var valueSeen = growthBook.GetFeatureValue("feature", -2);

            service.Gate(0).Set();
            var all = Task.WhenAll(replaced, waiting);
            (await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(all, "every load ends once its sticky buckets are loaded");
            await all;

            returned.Should().BeTrue("the newest answer's sticky buckets are loaded, and the replaced answer's are no longer needed");
            valueSeen.Should().Be(0);
        }
    }

    [Fact]
    public async Task AnInstalledAnswerReturnsOnlyOnceTheStickyBucketsOfTheAnswerThatReplacedItAreLoaded()
    {
        var service = new GatedPerCallStickyBucketService();
        service.Inner.SaveAssignments(new StickyAssignmentsDocument("id", "user-1", new Dictionary<string, string> { ["exp__0"] = "0" }));
        var (growthBook, answers) = Create(service);

        using (growthBook)
        {
            var replaced = growthBook.LoadFeaturesWithResult();
            var newest = growthBook.LoadFeaturesWithResult();

            answers[0].SetResult(Features());
            service.WaitUntilEntered(1);
            answers[1].SetResult(Features());
            service.WaitUntilEntered(2);
            service.Gate(0).Set();

            var returnedEarly = await Task.WhenAny(replaced, Task.Delay(500)) == replaced;
            var valueSeen = returnedEarly ? growthBook.GetFeatureValue("feature", -2) : (int?)null;

            service.Gate(1).Set();
            var all = Task.WhenAll(newest, replaced);
            (await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(all, "both loads end once the newest answer's sticky buckets are loaded");
            await all;

            returnedEarly.Should().BeFalse(
                "the load would hand back the newer answer's features before their sticky buckets are loaded (it saw " + valueSeen + ")");
            growthBook.GetFeatureValue("feature", -2).Should().Be(0);
        }
    }

    [Fact]
    public async Task ALoadOvertakenByAChangeReturnsOnlyOnceTheStickyBucketsOfTheAnswerThatReplacedTheChangesAreLoaded()
    {
        var service = new GatedPerCallStickyBucketService();
        service.Inner.SaveAssignments(new StickyAssignmentsDocument("id", "user-1", new Dictionary<string, string> { ["exp__0"] = "0" }));
        var (growthBook, answers) = Create(service);

        using (growthBook)
        {
            var overtaken = growthBook.LoadFeaturesWithResult();
            var changing = growthBook.SetRemoteGroupIds(new[] { "grp_1" });
            var current = growthBook.LoadFeaturesWithResult();

            answers[0].SetResult(Features());
            answers[1].SetResult(Features());
            service.WaitUntilEntered(1);
            answers[2].SetResult(Features());
            service.WaitUntilEntered(2);
            service.Gate(0).Set();

            var returnedEarly = await Task.WhenAny(overtaken, Task.Delay(500)) == overtaken;
            var valueSeen = returnedEarly ? growthBook.GetFeatureValue("feature", -2) : (int?)null;

            service.Gate(1).Set();
            var all = Task.WhenAll(overtaken, changing, current);
            (await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(all, "every load ends once the newest answer's sticky buckets are loaded");
            await all;

            returnedEarly.Should().BeFalse(
                "the load would hand back the newer answer's features before their sticky buckets are loaded (it saw " + valueSeen + ")");
            (await overtaken).Success.Should().BeTrue();
            growthBook.GetFeatureValue("feature", -2).Should().Be(0);
        }
    }

    private sealed class GatedPerCallStickyBucketService : IStickyBucketService
    {
        private readonly ConcurrentDictionary<int, ManualResetEventSlim> _gates = new ConcurrentDictionary<int, ManualResetEventSlim>();
        private int _calls;

        public InMemoryStickyBucketService Inner { get; } = new InMemoryStickyBucketService();

        public ManualResetEventSlim Gate(int call) => _gates.GetOrAdd(call, _ => new ManualResetEventSlim(false));

        public void WaitUntilEntered(int calls) =>
            SpinWait.SpinUntil(() => Volatile.Read(ref _calls) >= calls, TimeSpan.FromSeconds(5)).Should().BeTrue();

        public StickyAssignmentsDocument GetAssignments(string attributeName, string attributeValue) => Inner.GetAssignments(attributeName, attributeValue);

        public void SaveAssignments(StickyAssignmentsDocument document) => Inner.SaveAssignments(document);

        public IDictionary<string, StickyAssignmentsDocument> GetAllAssignments(IEnumerable<string> attributes)
        {
            var call = Interlocked.Increment(ref _calls) - 1;
            Gate(call).Wait(TimeSpan.FromSeconds(10));

            return Inner.GetAllAssignments(attributes);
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
