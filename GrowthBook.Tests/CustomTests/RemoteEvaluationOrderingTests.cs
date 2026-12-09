using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;
using GrowthBookSdk = GrowthBook;

namespace GrowthBook.Tests.CustomTests;

/// <summary>
/// A remotely evaluated instance installs only the answer to its newest request: one made for attributes it no longer
/// has must not replace it, whichever arrives last.
/// </summary>
public class RemoteEvaluationOrderingTests
{
    /// <summary>Answers each remote evaluation only when the test says so, and records what each one asked.</summary>
    private sealed class ControlledRepository
    {
        private readonly List<(Context Request, TaskCompletionSource<IDictionary<string, Feature>> Answer)> _calls =
            new List<(Context, TaskCompletionSource<IDictionary<string, Feature>>)>();

        public IGrowthBookFeatureRepository Repository { get; } = Substitute.For<IGrowthBookFeatureRepository>();

        /// <summary>Run inside the next request, on the thread that made it, before it returns.</summary>
        public Action OnNextRequest { get; set; }

        /// <summary>When set, the next request throws before returning a task.</summary>
        public bool ThrowOnNextRequest { get; set; }

        public ControlledRepository()
        {
            Repository.GetFeaturesWithContext(Arg.Any<Context>(), Arg.Any<GrowthBookRetrievalOptions>(), Arg.Any<CancellationToken?>())
                .Returns(call =>
                {
                    var answer = new TaskCompletionSource<IDictionary<string, Feature>>(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (_calls) _calls.Add((call.Arg<Context>(), answer));

                    var token = call.Arg<CancellationToken?>() ?? CancellationToken.None;
                    token.Register(() => answer.TrySetCanceled());

                    var onRequest = OnNextRequest;
                    OnNextRequest = null;
                    onRequest?.Invoke();

                    if (ThrowOnNextRequest)
                    {
                        ThrowOnNextRequest = false;
                        throw new InvalidOperationException("repository failed before returning a task");
                    }

                    return answer.Task;
                });
        }

        public int Count { get { lock (_calls) return _calls.Count; } }

        public Context Request(int index) { lock (_calls) return _calls[index].Request; }

        public void Answer(int index, string value)
        {
            TaskCompletionSource<IDictionary<string, Feature>> answer;
            lock (_calls) answer = _calls[index].Answer;
            answer.SetResult(new Dictionary<string, Feature> { ["flag"] = new Feature { DefaultValue = value } });
        }

        public void AnswerWithNoFeatures(int index)
        {
            TaskCompletionSource<IDictionary<string, Feature>> answer;
            lock (_calls) answer = _calls[index].Answer;
            answer.SetResult(null);
        }

        public void AnswerForItsUser(int index) => Answer(index, "for-" + Request(index).Attributes["id"].Value<string>());

        public void Fail(int index, string message = "remote evaluation failed")
        {
            TaskCompletionSource<IDictionary<string, Feature>> answer;
            lock (_calls) answer = _calls[index].Answer;
            answer.SetException(new FeatureLoadException(message, 503));
        }

        public void WaitFor(int count) =>
            SpinWait.SpinUntil(() => Count >= count, TimeSpan.FromSeconds(5)).Should().BeTrue($"{count} remote evaluations should have been asked for");
    }

    private static GrowthBookSdk.GrowthBook Create(ControlledRepository controlled, string userId) => new GrowthBookSdk.GrowthBook(new Context
    {
        RemoteEval = true,
        ClientKey = "sdk-test",
        ApiHost = "https://api.example.test",
        Attributes = new JObject { ["id"] = userId },
        FeatureRepository = controlled.Repository,
        LoggerFactory = NullLoggerFactory.Instance
    });

    private static string Flag(GrowthBookSdk.GrowthBook gb) => gb.GetFeatureValue("flag", "none");

    /// <summary>
    /// The request used to be built before the new attributes were assigned, so the server evaluated the previous user.
    /// </summary>
    [Fact]
    public void UpdatingTheAttributesEvaluatesForTheNewOnes()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-2" });

        controlled.WaitFor(1);
        controlled.Request(0).Attributes["id"].Value<string>().Should().Be("user-2");
    }

    [Fact]
    public void UpdatingTheAttributesFromAnObjectEvaluatesForTheNewOnes()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        gb.UpdateAttributes(new { id = "user-2" });

        controlled.WaitFor(1);
        controlled.Request(0).Attributes["id"].Value<string>().Should().Be("user-2");
    }

    [Fact]
    public void AnOlderAnswerArrivingLastDoesNotReplaceANewerOne()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-2" });
        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-3" });
        controlled.WaitFor(2);

        controlled.Answer(1, "for-user-3");
        SpinWait.SpinUntil(() => Flag(gb) == "for-user-3", TimeSpan.FromSeconds(5)).Should().BeTrue();

        controlled.Answer(0, "for-user-2");
        Thread.Sleep(200);

        Flag(gb).Should().Be("for-user-3", "the answer for user-2 was asked for before the attributes changed to user-3");
    }

    /// <summary>
    /// An answer for attributes the instance no longer has is not installed even when it arrives first: until the newer
    /// one comes, the instance keeps what it had rather than another user's features.
    /// </summary>
    [Fact]
    public void AnAnswerForAttributesNoLongerHeldIsNotInstalled()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-2" });
        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-3" });
        controlled.WaitFor(2);

        controlled.Answer(0, "for-user-2");
        Thread.Sleep(200);
        Flag(gb).Should().Be("none");

        controlled.Answer(1, "for-user-3");
        SpinWait.SpinUntil(() => Flag(gb) == "for-user-3", TimeSpan.FromSeconds(5)).Should().BeTrue();
    }

    /// <summary>
    /// A load whose request is overtaken by an attribute change waits for the newer evaluation rather than reporting
    /// success with features for the old attributes, or with none.
    /// </summary>
    [Fact]
    public async Task ALoadOvertakenByAnAttributeChangeWaitsForTheNewerEvaluation()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        var load = gb.LoadFeaturesWithResult();
        controlled.WaitFor(1);

        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-2" });
        controlled.WaitFor(2);

        controlled.Answer(0, "for-user-1");
        await Task.Delay(200);
        load.IsCompleted.Should().BeFalse("its answer was for user-1, and the instance now has user-2");

        controlled.Answer(1, "for-user-2");
        var result = await load.WaitAsync(TimeSpan.FromSeconds(5));

        result.Success.Should().BeTrue();
        Flag(gb).Should().Be("for-user-2");
    }

    [Fact]
    public async Task ALoadWaitingForANewerEvaluationCanBeCancelled()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");
        using var cancellation = new CancellationTokenSource();

        var load = gb.LoadFeaturesWithResult(cancellationToken: cancellation.Token);
        controlled.WaitFor(1);

        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-2" });
        controlled.WaitFor(2);

        controlled.Answer(0, "for-user-1");
        await Task.Delay(100);
        cancellation.Cancel();

        var result = await load.WaitAsync(TimeSpan.FromSeconds(5));

        result.Success.Should().BeFalse("the caller gave up before the newer evaluation answered");
        result.Exception.Should().BeAssignableTo<OperationCanceledException>();
    }

    /// <summary>
    /// A load started while an update's request is being made, before the update had published its attributes, read
    /// the old ones and took a higher number, so the old user's answer was installed over the new user's.
    /// </summary>
    [Fact]
    public async Task ALoadStartedDuringAnUpdatesRequestCarriesTheUpdatedAttributes()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");
        Task<FeatureLoadResult> load = null;

        controlled.OnNextRequest = () => load = gb.LoadFeaturesWithResult();
        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-2" });

        controlled.WaitFor(2);
        controlled.Request(1).Attributes["id"].Value<string>().Should().Be("user-2", "the update published its attributes before its request");

        controlled.AnswerForItsUser(0);
        controlled.AnswerForItsUser(1);

        (await load.WaitAsync(TimeSpan.FromSeconds(5))).Success.Should().BeTrue();
        Flag(gb).Should().Be("for-user-2");
    }

    /// <summary>
    /// A repository that throws before returning a task left the newest evaluation unfinished, and a load waiting for
    /// it never returned.
    /// </summary>
    [Fact]
    public async Task ALoadWaitingForAnEvaluationWhoseRepositoryThrewReturns()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        var load = gb.LoadFeaturesWithResult();
        controlled.WaitFor(1);

        controlled.ThrowOnNextRequest = true;
        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-2" });
        controlled.WaitFor(2);

        controlled.Answer(0, "for-user-1");

        var result = await load.WaitAsync(TimeSpan.FromSeconds(5));

        result.Success.Should().BeFalse("the newest evaluation, for user-2, failed");
        Flag(gb).Should().Be("none", "the answer for user-1 was overtaken");
    }

    [Fact]
    public async Task ALoadWaitingForAChangeThatBringsNoFeaturesReportsIt()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        var load = gb.LoadFeaturesWithResult();
        controlled.WaitFor(1);

        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-2" });
        controlled.WaitFor(2);

        controlled.Answer(0, "for-user-1");
        controlled.AnswerWithNoFeatures(1);

        (await load.WaitAsync(TimeSpan.FromSeconds(5))).Success.Should().BeFalse("the evaluation for user-2 brought no features");
        Flag(gb).Should().Be("none");
    }

    /// <summary>
    /// An overtaken request that fails says nothing about the current attributes. Its failure used to end the load
    /// instead of the load waiting for the newer evaluation.
    /// </summary>
    [Fact]
    public async Task AnOvertakenRequestThatFailsWaitsForTheNewerEvaluation()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        var load = gb.LoadFeaturesWithResult();
        controlled.WaitFor(1);

        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-2" });
        controlled.WaitFor(2);

        controlled.Fail(0);
        await Task.Delay(200);
        load.IsCompleted.Should().BeFalse("the failure was for user-1, and the instance now has user-2");

        controlled.Answer(1, "for-user-2");
        var result = await load.WaitAsync(TimeSpan.FromSeconds(5));

        result.Success.Should().BeTrue();
        Flag(gb).Should().Be("for-user-2");
    }

    /// <summary>
    /// Two updates at once, one to user-2 and one back to user-1. Deciding whether to evaluate, publishing the
    /// attributes and starting the request were separate steps, so the second update could compare against attributes
    /// the first had not recorded yet, decide nothing had changed, and leave the instance with user-1's attributes and
    /// user-2's features. Holding the ordering lock while both updates queue up makes them interleave.
    /// </summary>
    [Fact]
    public void UpdatesAtOnceEndWithFeaturesForTheAttributesThatWon()
    {
        var lockField = typeof(GrowthBookSdk.GrowthBook).GetField("_remoteEvaluationLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        lockField.Should().NotBeNull("the test holds the ordering lock to line the updates up");

        for (var round = 0; round < 50; round++)
        {
            var controlled = new ControlledRepository();
            using var gb = Create(controlled, "user-1");
            var gate = lockField.GetValue(gb);

            Task toUser2, backToUser1;

            Monitor.Enter(gate);

            try
            {
                toUser2 = Task.Run(() => gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-2" }));
                backToUser1 = Task.Run(() => gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-1" }));
                Thread.Sleep(20);
            }
            finally
            {
                Monitor.Exit(gate);
            }

            Task.WaitAll(new[] { toUser2, backToUser1 }, TimeSpan.FromSeconds(5)).Should().BeTrue();

            for (var i = 0; i < controlled.Count; i++)
            {
                controlled.AnswerForItsUser(i);
            }

            var expected = "for-" + gb.Attributes["id"].Value<string>();
            var installed = controlled.Count == 0 ? "none" : null;

            SpinWait.SpinUntil(() => Flag(gb) == (installed ?? expected), TimeSpan.FromSeconds(2));

            if (controlled.Count > 0)
            {
                Flag(gb).Should().Be(expected, $"in round {round} the instance holds {gb.Attributes["id"]}, so its features have to be for that user");
            }
        }
    }

    [Fact]
    public async Task ALoadNobodyOvertakesInstallsItsAnswer()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        var load = gb.LoadFeaturesWithResult();
        controlled.WaitFor(1);
        controlled.Answer(0, "for-user-1");

        (await load.WaitAsync(TimeSpan.FromSeconds(5))).Success.Should().BeTrue();
        Flag(gb).Should().Be("for-user-1");
    }

    /// <summary>
    /// Every load used to overtake the ones before it, even for the same attributes, so under steady use no answer was
    /// installed and the loads never returned.
    /// </summary>
    [Fact]
    public async Task LoadsThatOverlapForTheSameAttributesInstallTheirAnswers()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        var first = gb.LoadFeaturesWithResult();
        var second = gb.LoadFeaturesWithResult();
        controlled.WaitFor(2);

        controlled.Answer(0, "first");
        (await first.WaitAsync(TimeSpan.FromSeconds(5))).Success.Should().BeTrue();
        Flag(gb).Should().Be("first");

        var third = gb.LoadFeaturesWithResult();
        controlled.WaitFor(3);

        controlled.Answer(1, "second");
        (await second.WaitAsync(TimeSpan.FromSeconds(5))).Success.Should().BeTrue();
        Flag(gb).Should().Be("second");

        controlled.Answer(2, "third");
        (await third.WaitAsync(TimeSpan.FromSeconds(5))).Success.Should().BeTrue();
        Flag(gb).Should().Be("third");
    }

    [Fact]
    public async Task AnOlderAnswerForTheSameAttributesDoesNotReplaceANewerOne()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        var first = gb.LoadFeaturesWithResult();
        var second = gb.LoadFeaturesWithResult();
        controlled.WaitFor(2);

        controlled.Answer(1, "second");
        (await second.WaitAsync(TimeSpan.FromSeconds(5))).Success.Should().BeTrue();

        controlled.Answer(0, "first");
        (await first.WaitAsync(TimeSpan.FromSeconds(5))).Success.Should().BeTrue("the features it asked for are loaded");
        Flag(gb).Should().Be("second");
    }

    /// <summary>
    /// A load waiting for its own answer was made to wait for the newest request instead, so another caller cancelling
    /// that one failed it and its answer was dropped.
    /// </summary>
    [Fact]
    public async Task ACallerCancellingDoesNotFailAnotherLoadForTheSameAttributes()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");
        using var cancellation = new CancellationTokenSource();

        var patient = gb.LoadFeaturesWithResult();
        var impatient = gb.LoadFeaturesWithResult(cancellationToken: cancellation.Token);
        controlled.WaitFor(2);

        controlled.Answer(0, "for-user-1");
        cancellation.Cancel();

        (await patient.WaitAsync(TimeSpan.FromSeconds(5))).Success.Should().BeTrue();
        (await impatient.WaitAsync(TimeSpan.FromSeconds(5))).Exception.Should().BeAssignableTo<OperationCanceledException>();
        Flag(gb).Should().Be("for-user-1");
    }

    /// <summary>
    /// An overtaken load waited for whichever request was made last, so a request from another caller who then cancelled
    /// failed it.
    /// </summary>
    [Fact]
    public async Task AnOvertakenLoadIsNotFailedByAnotherCallerCancelling()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");
        using var cancellation = new CancellationTokenSource();

        var overtaken = gb.LoadFeaturesWithResult();
        controlled.WaitFor(1);

        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-2" });
        controlled.WaitFor(2);

        var impatient = gb.LoadFeaturesWithResult(cancellationToken: cancellation.Token);
        controlled.WaitFor(3);

        controlled.Answer(0, "for-user-1");
        cancellation.Cancel();
        (await impatient.WaitAsync(TimeSpan.FromSeconds(5))).Exception.Should().BeAssignableTo<OperationCanceledException>();
        overtaken.IsCompleted.Should().BeFalse("the update's own evaluation has not answered yet");

        controlled.Answer(1, "for-user-2");

        (await overtaken.WaitAsync(TimeSpan.FromSeconds(5))).Success.Should().BeTrue();
        Flag(gb).Should().Be("for-user-2");
    }

    /// <summary>
    /// Setting the remote group IDs evaluates again like an attribute change, and an answer asked for before them is not
    /// installed.
    /// </summary>
    [Fact]
    public async Task AnAnswerAskedForBeforeTheRemoteGroupIdsChangedIsNotInstalled()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        var load = gb.LoadFeaturesWithResult();
        controlled.WaitFor(1);

        var setting = gb.SetRemoteGroupIds(new[] { "grp_vip" });
        controlled.WaitFor(2);
        controlled.Request(1).RemoteGroupIds.Should().Equal("grp_vip");

        controlled.Answer(0, "before-groups");
        await Task.Delay(200);
        load.IsCompleted.Should().BeFalse("its answer was asked for before the groups were set");
        Flag(gb).Should().Be("none");

        controlled.Answer(1, "for-vip");

        await setting.WaitAsync(TimeSpan.FromSeconds(5));
        (await load.WaitAsync(TimeSpan.FromSeconds(5))).Success.Should().BeTrue();
        Flag(gb).Should().Be("for-vip");
    }

    /// <summary>
    /// The request used to be made under the lock attribute changes take, so a repository slow to return its task held
    /// up every update on the instance.
    /// </summary>
    [Theory]
    [InlineData("load")]
    [InlineData("attribute change")]
    [InlineData("remote group IDs")]
    public void AnUpdateIsNotHeldUpWhileARequestIsBeingMade(string slowRequest)
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");
        using var requestStarted = new ManualResetEventSlim();
        using var releaseRequest = new ManualResetEventSlim();

        controlled.OnNextRequest = () =>
        {
            requestStarted.Set();
            releaseRequest.Wait(TimeSpan.FromSeconds(10));
        };

        var starting = Task.Run(() =>
        {
            switch (slowRequest)
            {
                case "load":
                    _ = gb.LoadFeaturesWithResult();
                    break;
                case "attribute change":
                    gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-2" });
                    break;
                default:
                    _ = gb.SetRemoteGroupIds(new[] { "grp_vip" });
                    break;
            }
        });

        try
        {
            requestStarted.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();

            var update = Task.Run(() => gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-3" }));

            update.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("the slow request holds nothing the update needs");
        }
        finally
        {
            releaseRequest.Set();
        }

        starting.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
    }

    /// <summary>
    /// The request was given the instance's own attributes, so a merge made while it was on its way changed what it
    /// carried.
    /// </summary>
    [Fact]
    public void ARequestKeepsTheAttributesItWasMadeFor()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        _ = gb.LoadFeaturesWithResult();
        controlled.WaitFor(1);

        gb.MergeAttributes(new Dictionary<string, object> { ["plan"] = "pro" });

        controlled.Request(0).Attributes.ContainsKey("plan").Should().BeFalse("the request was made before the merge");
    }

    /// <summary>
    /// A load overtaken by one change and then another follows them to the newest, whether the first change's
    /// evaluation answers or fails once the second change has been made.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOvertakenLoadFollowsChangesInARowToTheNewest(bool firstChangeFails)
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        var load = gb.LoadFeaturesWithResult();
        controlled.WaitFor(1);

        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-2" });
        controlled.WaitFor(2);
        controlled.Answer(0, "for-user-1");
        await Task.Delay(200);

        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-3" });
        controlled.WaitFor(3);

        if (firstChangeFails)
        {
            controlled.Fail(1);
        }
        else
        {
            controlled.Answer(1, "for-user-2");
        }

        await Task.Delay(200);
        load.IsCompleted.Should().BeFalse("the evaluation for user-3 has not answered yet");
        Flag(gb).Should().Be("none");

        controlled.Answer(2, "for-user-3");

        (await load.WaitAsync(TimeSpan.FromSeconds(5))).Success.Should().BeTrue();
        Flag(gb).Should().Be("for-user-3");
    }

    /// <summary>
    /// A load waiting for one change's evaluation kept waiting for it after a newer change had been made and its features
    /// installed, until the obsolete request ended.
    /// </summary>
    [Fact]
    public async Task AWaitingLoadDoesNotWaitForTheRequestOfAChangeSinceReplaced()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        var load = gb.LoadFeaturesWithResult();
        controlled.WaitFor(1);

        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-2" });
        controlled.WaitFor(2);
        controlled.Answer(0, "for-user-1");
        await Task.Delay(200);
        load.IsCompleted.Should().BeFalse("it waits for the evaluation for user-2");

        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-3" });
        controlled.WaitFor(3);
        await Task.Delay(200);
        load.IsCompleted.Should().BeFalse("the evaluation for user-3 has not answered yet");

        controlled.Answer(2, "for-user-3");

        (await load.WaitAsync(TimeSpan.FromSeconds(5))).Success.Should().BeTrue("the request for user-2 is still unanswered, but its answer could never be installed");
        Flag(gb).Should().Be("for-user-3");
    }

    /// <summary>
    /// A load waiting for a change's evaluation kept waiting for its request after another load had installed features
    /// for the new attributes, though that request's answer could no longer be installed.
    /// </summary>
    [Fact]
    public async Task AWaitingLoadReturnsOnceAnotherLoadInstallsTheNewAttributes()
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        var load = gb.LoadFeaturesWithResult();
        controlled.WaitFor(1);

        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-2" });
        controlled.WaitFor(2);

        var another = gb.LoadFeaturesWithResult();
        controlled.WaitFor(3);

        controlled.Answer(0, "for-user-1");
        await Task.Delay(200);
        load.IsCompleted.Should().BeFalse("it waits for features for user-2");

        controlled.Answer(2, "for-user-2");

        (await another.WaitAsync(TimeSpan.FromSeconds(5))).Success.Should().BeTrue();
        (await load.WaitAsync(TimeSpan.FromSeconds(5))).Success.Should().BeTrue("the update's own request is still unanswered, but features for user-2 are installed");
        Flag(gb).Should().Be("for-user-2");
    }

    /// <summary>
    /// An overtaken load reported how the change's own evaluation ended even when another load had installed features
    /// for the new attributes by the time it came to wait.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOvertakenLoadSucceedsWhenAnotherLoadAlreadyInstalledTheNewAttributes(bool changeFails)
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        var load = gb.LoadFeaturesWithResult();
        controlled.WaitFor(1);

        gb.UpdateAttributes(new Dictionary<string, object> { ["id"] = "user-2" });
        controlled.WaitFor(2);

        var another = gb.LoadFeaturesWithResult();
        controlled.WaitFor(3);

        if (changeFails)
        {
            controlled.Fail(1);
        }
        else
        {
            controlled.AnswerWithNoFeatures(1);
        }

        await Task.Delay(200);
        controlled.Answer(2, "for-user-2");
        (await another.WaitAsync(TimeSpan.FromSeconds(5))).Success.Should().BeTrue();

        controlled.Answer(0, "for-user-1");

        (await load.WaitAsync(TimeSpan.FromSeconds(5))).Success.Should().BeTrue("features for user-2 are installed");
        Flag(gb).Should().Be("for-user-2");
    }

    /// <summary>
    /// An evaluation started by an attribute change that failed while no load was waiting for it left a faulted task
    /// nobody observed, which the runtime reports through TaskScheduler.UnobservedTaskException.
    /// </summary>
    [Fact]
    public void AFailedEvaluationNobodyWaitedForIsNotReportedAsUnobserved()
    {
        const string marker = "failed with nobody waiting";
        var unobserved = 0;

        void OnUnobserved(object sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.Flatten().InnerExceptions.Any(exception => exception.Message == marker))
            {
                Interlocked.Increment(ref unobserved);
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;

        try
        {
            FailAnEvaluationNobodyWaitsFor(marker);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            unobserved.Should().Be(0);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FailAnEvaluationNobodyWaitsFor(string message)
    {
        var controlled = new ControlledRepository();
        using var gb = Create(controlled, "user-1");

        var setting = gb.SetRemoteGroupIds(new[] { "grp_vip" });
        controlled.WaitFor(1);
        controlled.Fail(0, message);

        setting.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
    }
}
