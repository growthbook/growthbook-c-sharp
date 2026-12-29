using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Xunit;

namespace GrowthBook.Tests.CustomTests;

/// <summary>
/// Covers tracking calls made before a tracking callback exists. The reference SDK buffers them in
/// <c>_deferredTrackingCalls</c> and flushes on <c>setTrackingCallback</c>; without that, a
/// request-scoped or framework-managed setup that wires its sink after construction silently loses
/// every assignment made in between.
/// </summary>
public class DeferredTrackingCallTests : UnitTest
{
    private static Feature CreateExperimentFeature() => new Feature
    {
        DefaultValue = false,
        Rules = new List<FeatureRule>
        {
            new FeatureRule
            {
                Key = "my-experiment",
                Variations = new JArray(false, true),
                Coverage = 1d,
                Meta = new List<VariationMeta>
                {
                    new VariationMeta { Key = "0" },
                    new VariationMeta { Key = "1" }
                }
            }
        }
    };

    private static GrowthBook NewInstance(string userId = "user-1", Action<Experiment, ExperimentResult> trackingCallback = null, ILoggerFactory loggerFactory = null) =>
        new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = userId }),
            Features = new Dictionary<string, Feature> { ["experiment-feature"] = CreateExperimentFeature() },
            TrackingCallback = trackingCallback,
            LoggerFactory = loggerFactory
        });

    [Fact]
    public void AnAssignmentMadeBeforeACallbackExistsIsDeliveredWhenOneIsSet()
    {
        using var growthBook = NewInstance();

        growthBook.EvalFeature("experiment-feature");

        var tracked = new List<string>();

        growthBook.SetTrackingCallback((experiment, result) => tracked.Add(experiment.Key));

        tracked.Should().ContainSingle()
            .Which.Should().Be("my-experiment", "because the call was buffered while no sink existed and flushed once one was set");
    }

    [Fact]
    public void ADeferredCallIsDeliveredOnlyOnce()
    {
        using var growthBook = NewInstance();

        growthBook.EvalFeature("experiment-feature");

        var tracked = new List<string>();

        growthBook.SetTrackingCallback((experiment, result) => tracked.Add(experiment.Key));
        growthBook.FireDeferredTrackingCalls();
        growthBook.SetTrackingCallback((experiment, result) => tracked.Add(experiment.Key));

        tracked.Should().HaveCount(1, "because the flush empties the buffer - a second set or an explicit flush has nothing left to send");
    }

    [Fact]
    public void ReEvaluatingAfterAFlushDoesNotSendTheCallAgain()
    {
        using var growthBook = NewInstance();

        growthBook.EvalFeature("experiment-feature");

        var tracked = new List<string>();

        growthBook.SetTrackingCallback((experiment, result) => tracked.Add(experiment.Key));

        growthBook.EvalFeature("experiment-feature");
        growthBook.EvalFeature("experiment-feature");

        tracked.Should().HaveCount(1, "because the flush marks the assignment tracked, so the ordinary dedupe covers later evaluations");
    }

    [Fact]
    public void RepeatedAssignmentsCollapseIntoOneDeferredCall()
    {
        using var growthBook = NewInstance();

        growthBook.EvalFeature("experiment-feature");
        growthBook.EvalFeature("experiment-feature");
        growthBook.EvalFeature("experiment-feature");

        var tracked = new List<string>();

        growthBook.SetTrackingCallback((experiment, result) => tracked.Add(experiment.Key));

        tracked.Should().HaveCount(1, "because deferred calls are keyed the same way live ones are deduplicated");
    }

    [Fact]
    public void DistinctAssignmentsAreAllDeferredAndAllDelivered()
    {
        using var growthBook = NewInstance();

        growthBook.EvalFeature("experiment-feature");

        growthBook.UpdateAttributes(new { id = "user-2" });
        growthBook.EvalFeature("experiment-feature");

        var tracked = new List<ExperimentResult>();

        growthBook.SetTrackingCallback((experiment, result) => tracked.Add(result));

        tracked.Should().HaveCount(2, "because the two users are separate assignments, not a duplicate");
        tracked.ConvertAll(x => x.HashValue).Should().BeEquivalentTo(new[] { "user-1", "user-2" });
    }

    [Fact]
    public void AThrowingCallbackDoesNotStopTheRestOfTheFlush()
    {
        using var growthBook = NewInstance();

        growthBook.EvalFeature("experiment-feature");

        growthBook.UpdateAttributes(new { id = "user-2" });
        growthBook.EvalFeature("experiment-feature");

        var seen = 0;

        growthBook.SetTrackingCallback((experiment, result) =>
        {
            seen++;
            throw new InvalidOperationException("the consumer's sink is broken");
        });

        seen.Should().Be(2, "because a throwing sink is absorbed per call - it must not cut the flush short partway through");
    }

    [Fact]
    public void SettingTheCallbackToNullFlushesNothingAndKeepsTheBuffer()
    {
        using var growthBook = NewInstance();

        growthBook.EvalFeature("experiment-feature");

        growthBook.SetTrackingCallback(null);

        var tracked = new List<string>();

        growthBook.SetTrackingCallback((experiment, result) => tracked.Add(experiment.Key));

        tracked.Should().HaveCount(1, "because clearing the sink must not silently discard what was waiting for one");
    }

    [Fact]
    public void ACallbackSuppliedOnTheContextStillTracksImmediately()
    {
        var tracked = new List<string>();

        using var growthBook = NewInstance(trackingCallback: (experiment, result) => tracked.Add(experiment.Key));

        growthBook.EvalFeature("experiment-feature");

        tracked.Should().HaveCount(1, "because nothing about the constructor path changes - there is no sink to wait for");

        growthBook.FireDeferredTrackingCalls();

        tracked.Should().HaveCount(1, "because a call that already went out was never buffered");
    }

    [Fact]
    public void DisposingDiscardsTheBufferedCalls()
    {
        var growthBook = NewInstance();

        growthBook.EvalFeature("experiment-feature");

        growthBook.Dispose();

        var tracked = new List<string>();

        growthBook.SetTrackingCallback((experiment, result) => tracked.Add(experiment.Key));

        tracked.Should().BeEmpty("because a disposed instance holds no state - buffered calls must not outlive it");
    }

    [Fact]
    public void ACallDeferredByOneInstanceIsNotSentAgainOnceAnotherSharingItsRepositoryTrackedIt()
    {
        var repository = new SharedTrackingRepository();
        var tracked = new List<string>();

        using var deferring = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = new Dictionary<string, Feature> { ["experiment-feature"] = CreateExperimentFeature() },
            FeatureRepository = repository
        });
        using var tracking = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = new Dictionary<string, Feature> { ["experiment-feature"] = CreateExperimentFeature() },
            FeatureRepository = repository,
            TrackingCallback = (experiment, _) => tracked.Add("live:" + experiment.Key)
        });

        deferring.EvalFeature("experiment-feature");
        tracking.EvalFeature("experiment-feature");
        deferring.SetTrackingCallback((experiment, _) => tracked.Add("deferred:" + experiment.Key));

        tracked.Should().Equal(new[] { "live:my-experiment" }, "the instances share the repository the call was tracked through");
    }

    [Fact]
    public void AnAssignmentAlreadyTrackedIsNotBufferedOnceTheCallbackIsRemoved()
    {
        var repository = new SharedTrackingRepository();
        var tracked = new List<string>();

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = new Dictionary<string, Feature> { ["experiment-feature"] = CreateExperimentFeature() },
            FeatureRepository = repository,
            TrackingCallback = (_, result) => tracked.Add(result.HashValue)
        });

        growthBook.EvalFeature("experiment-feature");
        growthBook.SetTrackingCallback(null);
        growthBook.EvalFeature("experiment-feature");
        growthBook.UpdateAttributes(new { id = "user-2" });
        growthBook.EvalFeature("experiment-feature");

        repository.MarkAttempts.Clear();
        growthBook.SetTrackingCallback((_, result) => tracked.Add(result.HashValue));

        repository.MarkAttempts.Should().ContainSingle("the flush goes through every buffered call, and only the new assignment should be one")
            .Which.Should().Contain("user-2");
        tracked.Should().Equal("user-1", "user-2");
    }

    [Fact]
    public void ACallTheRepositoryFailsToMarkIsSentByTheNextFlush()
    {
        var logged = new List<(LogLevel Level, string Message, Exception Exception)>();
        var repository = new SharedTrackingRepository();
        var tracked = new List<string>();

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "synthetic-user-1" }),
            Features = new Dictionary<string, Feature> { ["experiment-feature"] = CreateExperimentFeature() },
            FeatureRepository = repository,
            LoggerFactory = new CapturingLoggerFactory(logged)
        });

        growthBook.EvalFeature("experiment-feature");
        growthBook.UpdateAttributes(new { id = "synthetic-user-2" });
        growthBook.EvalFeature("experiment-feature");

        repository.FailuresLeft = 1;
        growthBook.SetTrackingCallback((_, result) => tracked.Add(result.HashValue));

        tracked.Should().Equal(new[] { "synthetic-user-2" }, "one failure must not cost the calls after it");
        logged.Should().ContainSingle(x => x.Level == LogLevel.Error)
            .Which.Message.Should().Contain("my-experiment").And.NotContain("synthetic-user");

        growthBook.FireDeferredTrackingCalls();
        growthBook.FireDeferredTrackingCalls();

        tracked.Should().Equal(new[] { "synthetic-user-2", "synthetic-user-1" }, "the failed call waits for the next flush and is sent once");
        repository.MarkAttempts.Should().HaveCount(3, "a call that was sent leaves the buffer");
    }

    [Fact]
    public void ACallIsDeferredWhenTheRepositoryCannotTellWhetherItWasTracked()
    {
        var repository = new SharedTrackingRepository { FailsToCheck = true };
        var tracked = new List<string>();

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = new Dictionary<string, Feature> { ["experiment-feature"] = CreateExperimentFeature() },
            FeatureRepository = repository
        });

        growthBook.EvalFeature("experiment-feature");
        growthBook.SetTrackingCallback((_, result) => tracked.Add(result.HashValue));

        tracked.Should().Equal("user-1");
    }

    [Fact]
    public void ACallbackThatFlushesDoesNotNestOncePerDeferredCall()
    {
        using var growthBook = NewInstance();

        for (var i = 0; i < 20; i++)
        {
            growthBook.UpdateAttributes(new { id = $"user-{i}" });
            growthBook.EvalFeature("experiment-feature");
        }

        var (sent, depth, deepest) = (0, 0, 0);

        growthBook.SetTrackingCallback((_, _) =>
        {
            sent++;
            deepest = Math.Max(deepest, ++depth);
            growthBook.FireDeferredTrackingCalls();
            depth--;
        });

        sent.Should().Be(20);
        deepest.Should().Be(1, "a large buffer would otherwise overflow the stack");
    }

    [Fact]
    public void ACallThatFailsWhileTheInstanceIsDisposedIsNotKept()
    {
        var repository = new SharedTrackingRepository();
        var tracked = new List<string>();
        var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = new Dictionary<string, Feature> { ["experiment-feature"] = CreateExperimentFeature() },
            FeatureRepository = repository
        });

        growthBook.EvalFeature("experiment-feature");
        growthBook.UpdateAttributes(new { id = "user-2" });
        growthBook.EvalFeature("experiment-feature");

        growthBook.SetTrackingCallback((_, _) =>
        {
            growthBook.Dispose();
            repository.FailuresLeft = 1;
        });
        growthBook.SetTrackingCallback((_, result) => tracked.Add(result.HashValue));

        repository.MarkAttempts.Should().HaveCount(2);
        tracked.Should().BeEmpty();
    }

    [Fact]
    public void ACallThatFailsBeforeDisposalHasFinishedIsNotKept()
    {
        var repository = new SharedTrackingRepository();
        var tracked = new List<string>();
        var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = new Dictionary<string, Feature> { ["experiment-feature"] = CreateExperimentFeature() },
            FeatureRepository = repository
        });

        growthBook.EvalFeature("experiment-feature");

        using var marking = new System.Threading.ManualResetEventSlim();
        using var fail = new System.Threading.ManualResetEventSlim();

        repository.FailuresLeft = 1;
        repository.OnMark = () =>
        {
            marking.Set();
            fail.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        };

        var flush = System.Threading.Tasks.Task.Run(() => growthBook.SetTrackingCallback((_, _) => { }));

        marking.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        repository.OnMark = null;
        repository.OnCancel = () =>
        {
            fail.Set();
            flush.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        };

        growthBook.Dispose();
        growthBook.SetTrackingCallback((experiment, _) => tracked.Add(experiment.Key));

        repository.MarkAttempts.Should().HaveCount(1);
        tracked.Should().BeEmpty();
    }

    [Fact]
    public void TheLogNamesTheExperimentButNotTheUser()
    {
        var logged = new List<(LogLevel Level, string Message, Exception Exception)>();

        using var growthBook = NewInstance("synthetic-user-1", loggerFactory: new CapturingLoggerFactory(logged));

        growthBook.EvalFeature("experiment-feature");
        growthBook.SetTrackingCallback((_, _) => throw new InvalidOperationException("the consumer's sink is broken"));
        growthBook.UpdateAttributes(new { id = "synthetic-user-2" });
        growthBook.EvalFeature("experiment-feature");

        logged.Should().NotContain(x => x.Message.Contains("synthetic-user"), "a user id is personal data, and the log goes wherever the host sends it");
        logged.Should().ContainSingle(x => x.Message.StartsWith("Deferred")).Which.Message.Should().Contain("my-experiment");
        logged.Where(x => x.Level == LogLevel.Error).Should().HaveCount(2, "the callback throws once in the flush and once on a live call")
            .And.OnlyContain(x => x.Message.Contains("my-experiment") && x.Exception is InvalidOperationException);
    }

    private sealed class CapturingLoggerFactory : ILoggerFactory, ILogger
    {
        private readonly List<(LogLevel Level, string Message, Exception Exception)> _logged;

        public CapturingLoggerFactory(List<(LogLevel Level, string Message, Exception Exception)> logged) => _logged = logged;

        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public IDisposable BeginScope<TState>(TState state) => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) =>
            _logged.Add((logLevel, formatter(state, exception), exception));
    }

    private sealed class SharedTrackingRepository : IGrowthBookFeatureRepository
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _tracked = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();

        public List<string> MarkAttempts { get; } = new List<string>();
        public int FailuresLeft { get; set; }
        public bool FailsToCheck { get; set; }
        public Action OnMark { get; set; }
        public Action OnCancel { get; set; }

        public void Cancel() => OnCancel?.Invoke();
        public System.Threading.Tasks.Task<IDictionary<string, Feature>> GetFeatures(GrowthBookRetrievalOptions options = null, System.Threading.CancellationToken? cancellationToken = null) => System.Threading.Tasks.Task.FromResult<IDictionary<string, Feature>>(null);
        public System.Threading.Tasks.Task<IDictionary<string, Feature>> GetFeaturesWithContext(Context context, GrowthBookRetrievalOptions options = null, System.Threading.CancellationToken? cancellationToken = null) => System.Threading.Tasks.Task.FromResult<IDictionary<string, Feature>>(null);
        public bool HasIdenticalAssignment(string experimentKey, ExperimentAssignment assignment) => false;
        public void RecordAssignment(string experimentKey, ExperimentAssignment assignment) { }
        public bool IsAlreadyTracked(string trackingKey) => FailsToCheck ? throw new InvalidOperationException("the repository is down") : _tracked.ContainsKey(trackingKey);
        public void MarkAsTracked(string trackingKey) => _tracked.TryAdd(trackingKey, 0);
        public bool TryMarkAsTracked(string trackingKey)
        {
            MarkAttempts.Add(trackingKey);
            OnMark?.Invoke();

            if (FailuresLeft > 0)
            {
                FailuresLeft--;
                throw new InvalidOperationException("the repository is down");
            }

            return _tracked.TryAdd(trackingKey, 0);
        }
    }
}
