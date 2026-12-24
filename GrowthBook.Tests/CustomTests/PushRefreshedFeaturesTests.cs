// GrowthBookFactory is deprecated in favour of GrowthBookClient, and these exercise instances that share one
// repository through it on purpose: it still ships and still has to work.
#pragma warning disable CS0618
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Api;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace GrowthBook.Tests.CustomTests;

/// <summary>
/// Covers refreshed features being pushed into live instances rather than only into the cache.
/// The reference SDK does this in <c>onNewFeatureData</c>, which hands each new payload to every
/// subscribed instance via <c>setPayload</c>; without it a long-lived instance keeps evaluating the
/// snapshot it was constructed with, so features arriving over a streaming connection never reach the
/// synchronous accessors at all.
/// </summary>
public class PushRefreshedFeaturesTests
{
    private static Feature FlagWith(bool value) => new Feature { DefaultValue = value };

    private static Dictionary<string, Feature> FeatureSet(bool value) =>
        new Dictionary<string, Feature> { ["flag"] = FlagWith(value) };

    private static FeatureRepository CreateRepository(out InMemoryFeatureCache cache)
    {
        cache = new InMemoryFeatureCache(cacheExpirationInSeconds: 60);

        return new FeatureRepository(
            NullLogger<FeatureRepository>.Instance,
            cache,
            Substitute.For<IGrowthBookFeatureRefreshWorker>());
    }

    [Fact]
    public async Task ASynchronousEvaluationSeesFeaturesThatArrivedAfterConstruction()
    {
        var repository = CreateRepository(out var cache);

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = FeatureSet(false),
            FeatureRepository = repository
        });

        growthBook.IsOn("flag").Should().BeFalse("because that is the snapshot it was constructed with");

        // Exactly what the streaming path does: write the new definitions into the cache.
        await cache.RefreshWith(FeatureSet(true));

        growthBook.IsOn("flag").Should().BeTrue(
            "because a refresh has to reach the instance - the synchronous accessors never reload, so a cache-only update would be invisible to them forever");
    }

    [Fact]
    public async Task APushedRefreshLoadsTheStickyBucketsItsExperimentsNeed()
    {
        var repository = CreateRepository(out var cache);
        var stickyBuckets = new global::GrowthBook.Services.InMemoryStickyBucketService();
        stickyBuckets.SaveAssignments(new StickyAssignmentsDocument("id", "user-1", new Dictionary<string, string> { ["exp__0"] = "0" }));

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            StickyBucketService = stickyBuckets
        });

        await cache.RefreshWith(new Dictionary<string, Feature>
        {
            ["feature"] = new Feature
            {
                DefaultValue = -1,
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
        });

        SpinWait.SpinUntil(() => growthBook.Features.ContainsKey("feature"), TimeSpan.FromSeconds(5)).Should().BeTrue();
        growthBook.GetFeatureValue("feature", -2).Should().Be(0,
            "the experiment arrived with the refresh, so the user's stored assignment has to be loaded then, as the JavaScript SDK does in setPayload");
    }

    [Fact]
    public async Task APushedRefreshLoadsTheStickyBucketsBeforeItsFeaturesAreServed()
    {
        var repository = CreateRepository(out var cache);
        var stickyBuckets = Substitute.For<global::GrowthBook.Services.IStickyBucketService>();
        GrowthBook growthBook = null;
        bool? servedWhileLoading = null;

        stickyBuckets.GetAllAssignments(Arg.Any<IEnumerable<string>>()).Returns(_ =>
        {
            servedWhileLoading = growthBook?.Features.ContainsKey("new-flag");

            return new Dictionary<string, StickyAssignmentsDocument>();
        });

        using (growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            StickyBucketService = stickyBuckets
        }))
        {
            await cache.RefreshWith(new Dictionary<string, Feature>
            {
                ["new-flag"] = new Feature
                {
                    Rules = new List<FeatureRule> { new FeatureRule { Key = "exp", Variations = new JArray(0, 1), HashAttribute = "id" } }
                }
            });

            SpinWait.SpinUntil(() => growthBook.Features.ContainsKey("new-flag"), TimeSpan.FromSeconds(5)).Should().BeTrue();
            servedWhileLoading.Should().BeFalse(
                "an evaluation of the new features before their assignments are loaded would hash the user afresh and save that over the stored one");
        }
    }

    private static Dictionary<string, Feature> ExperimentFeature() => new Dictionary<string, Feature>
    {
        ["new-flag"] = new Feature
        {
            Rules = new List<FeatureRule> { new FeatureRule { Key = "exp", Variations = new JArray(0, 1), HashAttribute = "id" } }
        }
    };

    private static global::GrowthBook.Services.IStickyBucketService BlockingStickyBuckets(ManualResetEventSlim gate, CountdownEvent entered = null)
    {
        var stickyBuckets = Substitute.For<global::GrowthBook.Services.IStickyBucketService>();

        stickyBuckets.GetAllAssignments(Arg.Any<IEnumerable<string>>()).Returns(_ =>
        {
            entered?.Signal();
            gate.Wait(TimeSpan.FromSeconds(10));

            return new Dictionary<string, StickyAssignmentsDocument>();
        });

        return stickyBuckets;
    }

    [Fact]
    public async Task ASlowStickyBucketServiceDoesNotHoldUpTheRefreshForAnyone()
    {
        var repository = CreateRepository(out var cache);
        using var gate = new ManualResetEventSlim(false);

        using var withService = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            StickyBucketService = BlockingStickyBuckets(gate)
        });
        using var withoutService = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-2" }),
            FeatureRepository = repository
        });

        var refreshing = Task.Run(() => cache.RefreshWith(ExperimentFeature()));

        refreshing.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("the stream that delivered the refresh must not wait on an instance's sticky bucket service");
        withoutService.Features.Should().ContainKey("new-flag", "an instance without sticky buckets still sees the refresh at once");
        withService.Features.Should().NotContainKey("new-flag", "its features wait for the assignments they need");

        gate.Set();

        SpinWait.SpinUntil(() => withService.Features.ContainsKey("new-flag"), TimeSpan.FromSeconds(5)).Should().BeTrue();
        await refreshing;
    }

    [Fact]
    public void InstancesLoadTheirStickyBucketsAtTheSameTime()
    {
        var repository = CreateRepository(out var cache);
        using var gate = new ManualResetEventSlim(false);
        using var entered = new CountdownEvent(2);

        using var first = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            StickyBucketService = BlockingStickyBuckets(gate, entered)
        });
        using var second = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-2" }),
            FeatureRepository = repository,
            StickyBucketService = BlockingStickyBuckets(gate, entered)
        });

        var refreshing = Task.Run(() => cache.RefreshWith(ExperimentFeature()));

        var bothLoading = entered.Wait(TimeSpan.FromSeconds(5));
        gate.Set();
        refreshing.Wait(TimeSpan.FromSeconds(30));

        bothLoading.Should().BeTrue("one instance's sticky bucket service is not waited on before the next is asked, as in the JavaScript SDK");
    }

    private static Dictionary<string, Feature> ExperimentFeatures(bool flag) => new Dictionary<string, Feature>
    {
        ["flag"] = FlagWith(flag),
        ["new-flag"] = ExperimentFeature()["new-flag"]
    };

    [Fact]
    public void RefreshesArrivingWhileAnInstanceLoadsItsStickyBucketsCostOneMoreLoad()
    {
        var repository = new ControllableRepository();
        using var gate = new ManualResetEventSlim(false);
        var calls = 0;
        var inFlight = 0;
        var mostInFlight = 0;
        var stickyBuckets = Substitute.For<global::GrowthBook.Services.IStickyBucketService>();

        stickyBuckets.GetAllAssignments(Arg.Any<IEnumerable<string>>()).Returns(_ =>
        {
            Interlocked.Increment(ref calls);
            var now = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref mostInFlight, now);
            gate.Wait(TimeSpan.FromSeconds(10));
            Interlocked.Decrement(ref inFlight);

            return new Dictionary<string, StickyAssignmentsDocument>();
        });

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            StickyBucketService = stickyBuckets
        });

        repository.Push(1, ExperimentFeatures(false));
        SpinWait.SpinUntil(() => Volatile.Read(ref inFlight) == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();

        repository.Push(2, ExperimentFeatures(false));
        repository.Push(3, ExperimentFeatures(true));
        SpinWait.SpinUntil(() => Volatile.Read(ref inFlight) > 1, TimeSpan.FromMilliseconds(500));
        gate.Set();

        SpinWait.SpinUntil(() => growthBook.IsOn("flag"), TimeSpan.FromSeconds(5)).Should().BeTrue("the newest refresh is the one installed");
        mostInFlight.Should().Be(1, "an instance loads for one refresh at a time, so a burst does not take a thread each");
        calls.Should().Be(2, "the refreshes that arrived during the first load are folded into one");
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;

        while (value > (current = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    [Fact]
    public async Task ALoadOvertakenByARefreshStillLoadingItsStickyBucketsWaitsForIt()
    {
        var repository = new ControllableRepository { Result = ExperimentFeatures(false) };
        using var gate = new ManualResetEventSlim(false);
        var calls = 0;
        var stickyBuckets = Substitute.For<global::GrowthBook.Services.IStickyBucketService>();

        stickyBuckets.GetAllAssignments(Arg.Any<IEnumerable<string>>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                gate.Wait(TimeSpan.FromSeconds(10));
            }

            return new Dictionary<string, StickyAssignmentsDocument>();
        });

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            StickyBucketService = stickyBuckets
        });

        var load = Task.Run(() => growthBook.LoadFeaturesWithResult());
        repository.WaitUntilFetching().Should().BeTrue();

        repository.Push(1, ExperimentFeatures(true));
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();
        repository.FinishFetch();

        load.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("a refresh that arrived during the load is newer than its result, even before it is installed");

        gate.Set();
        await load;

        growthBook.IsOn("flag").Should().BeTrue("the load's older result must not replace the refresh that overtook it");
    }

    [Fact]
    public void AStickyBucketServiceIsNotCalledForAnInstanceDisposedWhileARefreshWaited()
    {
        var repository = new ControllableRepository();
        using var gate = new ManualResetEventSlim(false);
        var calls = 0;
        var stickyBuckets = Substitute.For<global::GrowthBook.Services.IStickyBucketService>();

        stickyBuckets.GetAllAssignments(Arg.Any<IEnumerable<string>>()).Returns(_ =>
        {
            Interlocked.Increment(ref calls);
            gate.Wait(TimeSpan.FromSeconds(10));

            return new Dictionary<string, StickyAssignmentsDocument>();
        });

        var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            StickyBucketService = stickyBuckets
        });

        repository.Push(1, ExperimentFeatures(false));
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();
        repository.Push(2, ExperimentFeatures(true));

        var disposing = new Thread(() => growthBook.Dispose());
        disposing.Start();
        var waitedForTheLoad = SpinWait.SpinUntil(() => (disposing.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(5));
        gate.Set();
        disposing.Join(TimeSpan.FromSeconds(5)).Should().BeTrue();

        SpinWait.SpinUntil(() => Volatile.Read(ref calls) > 1, TimeSpan.FromMilliseconds(500));
        waitedForTheLoad.Should().BeTrue("the caller may release the service as soon as the instance is disposed");
        calls.Should().Be(1, "the service may belong to a scope that ended with the instance");
    }

    [Fact]
    public void DisposingDoesNotWaitIndefinitelyForAStalledStickyBucketService()
    {
        var repository = new ControllableRepository();
        using var gate = new ManualResetEventSlim(false);
        var calls = 0;
        var stickyBuckets = Substitute.For<global::GrowthBook.Services.IStickyBucketService>();
        var warnings = new WarningsProvider();
        using var loggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder => builder.AddProvider(warnings));

        stickyBuckets.GetAllAssignments(Arg.Any<IEnumerable<string>>()).Returns(_ =>
        {
            Interlocked.Increment(ref calls);
            gate.Wait(TimeSpan.FromSeconds(10));

            return new Dictionary<string, StickyAssignmentsDocument>();
        });

        var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            StickyBucketService = stickyBuckets,
            LoggerFactory = loggerFactory
        });
        growthBook.RefreshesStopTimeout = TimeSpan.FromMilliseconds(200);

        try
        {
            repository.Push(1, ExperimentFeatures(false));
            SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();
            repository.Push(2, ExperimentFeatures(true));

            var disposing = new Thread(() => growthBook.Dispose());
            disposing.Start();

            disposing.Join(TimeSpan.FromSeconds(3)).Should().BeTrue("the service is waited for only up to the timeout");
            warnings.Messages.Should().Contain(message => message.Contains("sticky bucket service"));
        }
        finally
        {
            gate.Set();
        }

        SpinWait.SpinUntil(() => Volatile.Read(ref calls) > 1, TimeSpan.FromMilliseconds(500));
        calls.Should().Be(1, "the load still running when the instance was disposed installs nothing and loads no more");
    }

    [Fact]
    public void ALoggerFailingOnTheDisposalTimeoutWarningDoesNotStopDisposing()
    {
        var repository = new ControllableRepository();
        using var gate = new ManualResetEventSlim(false);
        var calls = 0;
        var stickyBuckets = Substitute.For<global::GrowthBook.Services.IStickyBucketService>();
        var loggerFactory = new ThrowingOnWarningsLoggerFactory();

        stickyBuckets.GetAllAssignments(Arg.Any<IEnumerable<string>>()).Returns(_ =>
        {
            Interlocked.Increment(ref calls);
            gate.Wait(TimeSpan.FromSeconds(10));

            return new Dictionary<string, StickyAssignmentsDocument>();
        });

        var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            StickyBucketService = stickyBuckets,
            LoggerFactory = loggerFactory
        });
        growthBook.RefreshesStopTimeout = TimeSpan.FromMilliseconds(200);

        try
        {
            repository.Push(1, ExperimentFeatures(true));
            SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();

            Exception thrown = null;
            var disposing = new Thread(() =>
            {
                try
                {
                    growthBook.Dispose();
                }
                catch (Exception ex)
                {
                    thrown = ex;
                }
            });
            disposing.Start();

            disposing.Join(TimeSpan.FromSeconds(3)).Should().BeTrue();
            loggerFactory.WarningsAttempted.Should().BeGreaterThan(0, "the disposal timed out and tried to warn");
            thrown.Should().BeNull("a failing logger must not abort disposing");
            repository.Subscribers.Should().Be(0, "the instance still unsubscribes from the repository");
        }
        finally
        {
            gate.Set();
        }
    }

    /// <summary>
    /// A logger factory of the application's own, not Microsoft.Extensions.Logging's, which would wrap the failure in an
    /// <see cref="AggregateException"/>.
    /// </summary>
    private sealed class ThrowingOnWarningsLoggerFactory : Microsoft.Extensions.Logging.ILoggerFactory, Microsoft.Extensions.Logging.ILogger
    {
        private int _warningsAttempted;

        public int WarningsAttempted => Volatile.Read(ref _warningsAttempted);

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider)
        {
        }

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                Interlocked.Increment(ref _warningsAttempted);
                throw new InvalidOperationException("logging sink down");
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class WarningsProvider : Microsoft.Extensions.Logging.ILoggerProvider, Microsoft.Extensions.Logging.ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Messages { get; } = new System.Collections.Concurrent.ConcurrentQueue<string>();

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => this;

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                Messages.Enqueue(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public void AnAssignmentSavedWhileARefreshWasOvertakenReachesTheNewerOne()
    {
        var repository = new ControllableRepository();
        using var gate = new ManualResetEventSlim(false);
        var calls = 0;
        var stored = new global::GrowthBook.Services.InMemoryStickyBucketService();
        var stickyBuckets = Substitute.For<global::GrowthBook.Services.IStickyBucketService>();

        stickyBuckets.GetAllAssignments(Arg.Any<IEnumerable<string>>()).Returns(call =>
        {
            var read = stored.GetAllAssignments(call.Arg<IEnumerable<string>>());

            if (Interlocked.Increment(ref calls) == 1)
            {
                gate.Wait(TimeSpan.FromSeconds(10));
            }

            return read;
        });

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            StickyBucketService = stickyBuckets
        });

        repository.Push(1, ExperimentFeature());
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();
        repository.Push(2, StickyExperimentFeature());
        stored.SaveAssignments(new StickyAssignmentsDocument("id", "user-1", new Dictionary<string, string> { ["exp__0"] = "0" }));
        gate.Set();

        SpinWait.SpinUntil(() => growthBook.Features.ContainsKey("feature"), TimeSpan.FromSeconds(5)).Should().BeTrue();
        growthBook.GetFeatureValue("feature", -2).Should().Be(0,
            "another instance saved variation 0 after the first read, and the weights alone would give 1");
    }

    [Fact]
    public void RefreshesArrivingFasterThanTheStickyBucketServiceAnswersAreInstalledAfterOneMoreLoad()
    {
        var repository = new ControllableRepository();
        using var first = new ManualResetEventSlim(false);
        using var second = new ManualResetEventSlim(false);
        var calls = 0;
        var stickyBuckets = Substitute.For<global::GrowthBook.Services.IStickyBucketService>();

        stickyBuckets.GetAllAssignments(Arg.Any<IEnumerable<string>>()).Returns(_ =>
        {
            var call = Interlocked.Increment(ref calls);
            (call == 1 ? first : call == 2 ? second : null)?.Wait(TimeSpan.FromSeconds(10));

            return new Dictionary<string, StickyAssignmentsDocument>();
        });

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            StickyBucketService = stickyBuckets
        });

        repository.Push(1, ExperimentFeatures(false));
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();
        repository.Push(2, ExperimentFeatures(false));
        first.Set();
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 2, TimeSpan.FromSeconds(5)).Should().BeTrue();
        repository.Push(3, ExperimentFeatures(true));
        second.Set();

        SpinWait.SpinUntil(() => growthBook.IsOn("flag"), TimeSpan.FromSeconds(5)).Should().BeTrue("the newest refresh is the one installed");
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) > 2, TimeSpan.FromMilliseconds(300));
        calls.Should().Be(2, "a refresh overtaken twice in a row is installed on the second load, so a stream of refreshes cannot keep the instance waiting");
    }

    private static global::GrowthBook.Services.IStickyBucketService GatedPerCall(ManualResetEventSlim[] gates, Func<int> count, bool failing = false)
    {
        var stickyBuckets = Substitute.For<global::GrowthBook.Services.IStickyBucketService>();

        stickyBuckets.GetAllAssignments(Arg.Any<IEnumerable<string>>()).Returns(_ =>
        {
            var call = count();

            if (call <= gates.Length)
            {
                gates[call - 1].Wait(TimeSpan.FromSeconds(10));
            }

            return failing ? throw new InvalidOperationException("The sticky bucket store is down") : new Dictionary<string, StickyAssignmentsDocument>();
        });

        return stickyBuckets;
    }

    private static Dictionary<string, Feature> DeviceExperimentFeatures() => new Dictionary<string, Feature>
    {
        ["flag"] = FlagWith(true),
        ["device-flag"] = new Feature
        {
            Rules = new List<FeatureRule> { new FeatureRule { Key = "device-exp", Variations = new JArray(0, 1), HashAttribute = "deviceId" } }
        }
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARefreshOvertakenTwiceIsLoadedForAgainOnlyWhenTheLoadMissedSomethingItNeeds(bool needsAnotherIdentifier)
    {
        var repository = new ControllableRepository();
        using var first = new ManualResetEventSlim(false);
        using var second = new ManualResetEventSlim(false);
        var calls = 0;

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1", deviceId = "device-1" }),
            FeatureRepository = repository,
            StickyBucketService = GatedPerCall(new[] { first, second }, () => Interlocked.Increment(ref calls))
        });

        repository.Push(1, ExperimentFeatures(false));
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();
        repository.Push(2, ExperimentFeatures(false));
        first.Set();
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 2, TimeSpan.FromSeconds(5)).Should().BeTrue();
        repository.Push(3, needsAnotherIdentifier ? DeviceExperimentFeatures() : ExperimentFeatures(true));
        second.Set();

        SpinWait.SpinUntil(() => growthBook.IsOn("flag"), TimeSpan.FromSeconds(5)).Should().BeTrue("the newest refresh is the one installed");
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) > (needsAnotherIdentifier ? 3 : 2), TimeSpan.FromMilliseconds(300));
        calls.Should().Be(needsAnotherIdentifier ? 3 : 2, needsAnotherIdentifier
            ? "the second load did not bring the assignments the newest refresh needs"
            : "the second load brought all the newest refresh needs");
    }

    [Fact]
    public void RefreshesArrivingWhileTheStickyBucketServiceFailsAreInstalledAfterOneMoreLoad()
    {
        var repository = new ControllableRepository();
        using var first = new ManualResetEventSlim(false);
        using var second = new ManualResetEventSlim(false);
        var calls = 0;

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            StickyBucketService = GatedPerCall(new[] { first, second }, () => Interlocked.Increment(ref calls), failing: true)
        });

        repository.Push(1, ExperimentFeatures(false));
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();
        repository.Push(2, ExperimentFeatures(false));
        first.Set();
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 2, TimeSpan.FromSeconds(5)).Should().BeTrue();
        repository.Push(3, ExperimentFeatures(true));
        second.Set();

        SpinWait.SpinUntil(() => growthBook.IsOn("flag"), TimeSpan.FromSeconds(5)).Should().BeTrue(
            "reading a failing service again does not help, so the newest refresh is installed as one is when nothing overtakes it");
        calls.Should().Be(2);
    }

    [Fact]
    public void ARefreshOvertakenAfterAnEarlierOneWasInstalledIsLoadedForAgain()
    {
        var repository = new ControllableRepository();
        var gates = Enumerable.Range(0, 4).Select(_ => new ManualResetEventSlim(false)).ToArray();
        var calls = 0;

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            StickyBucketService = GatedPerCall(gates, () => Interlocked.Increment(ref calls))
        });

        repository.Push(1, ExperimentFeatures(false));
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();
        repository.Push(2, ExperimentFeatures(false));
        gates[0].Set();
        gates[1].Set();
        SpinWait.SpinUntil(() => growthBook.Features.ContainsKey("new-flag"), TimeSpan.FromSeconds(5)).Should().BeTrue();

        repository.Push(3, ExperimentFeatures(false));
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 3, TimeSpan.FromSeconds(5)).Should().BeTrue();
        repository.Push(4, ExperimentFeatures(true));
        gates[2].Set();
        gates[3].Set();

        SpinWait.SpinUntil(() => growthBook.IsOn("flag"), TimeSpan.FromSeconds(5)).Should().BeTrue();
        calls.Should().Be(4, "an install ends the run of overtaken loads, so the next overtaken refresh is loaded for again");

        foreach (var gate in gates)
        {
            gate.Dispose();
        }
    }

    [Fact]
    public void AnInstanceDisposedByItsOwnStickyBucketServiceDuringARefreshDoesNotWaitForItself()
    {
        var repository = new ControllableRepository();
        GrowthBook growthBook = null;
        var disposedInside = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stickyBuckets = Substitute.For<global::GrowthBook.Services.IStickyBucketService>();

        stickyBuckets.GetAllAssignments(Arg.Any<IEnumerable<string>>()).Returns(_ =>
        {
            growthBook.Dispose();
            disposedInside.TrySetResult(true);

            return new Dictionary<string, StickyAssignmentsDocument>();
        });

        growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            StickyBucketService = stickyBuckets
        });

        repository.Push(1, ExperimentFeatures(true));

        disposedInside.Task.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("the load cannot wait for itself to finish");
        SpinWait.SpinUntil(() => growthBook.Features.ContainsKey("flag"), TimeSpan.FromMilliseconds(300));
        growthBook.Features.Should().BeEmpty("the instance was disposed before the refresh could be installed");
    }

    private static Dictionary<string, Feature> StickyExperimentFeature() => new Dictionary<string, Feature>
    {
        ["feature"] = new Feature
        {
            DefaultValue = -1,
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

    [Fact]
    public void ARefreshOvertakenWhileItsStickyBucketsLoadIsNeverServed()
    {
        var repository = new ControllableRepository();
        using var gate = new ManualResetEventSlim(false);
        GrowthBook growthBook = null;
        var calls = 0;
        bool? overtakenServed = null;
        var stickyBuckets = Substitute.For<global::GrowthBook.Services.IStickyBucketService>();

        stickyBuckets.GetAllAssignments(Arg.Any<IEnumerable<string>>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                gate.Wait(TimeSpan.FromSeconds(10));
            }
            else
            {
                overtakenServed = growthBook.Features.ContainsKey("flag");
            }

            return new Dictionary<string, StickyAssignmentsDocument>();
        });

        using (growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1", deviceId = "device-1" }),
            FeatureRepository = repository,
            StickyBucketService = stickyBuckets
        }))
        {
            repository.Push(1, ExperimentFeatures(false));
            SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();
            repository.Push(2, new Dictionary<string, Feature>
            {
                ["device-flag"] = new Feature
                {
                    Rules = new List<FeatureRule> { new FeatureRule { Key = "device-exp", Variations = new JArray(0, 1), HashAttribute = "deviceId" } }
                }
            });
            gate.Set();

            SpinWait.SpinUntil(() => growthBook.Features.ContainsKey("device-flag"), TimeSpan.FromSeconds(5))
                .Should().BeTrue("the newest refresh is the one installed");
            growthBook.Features.Should().NotContainKey("flag");
            calls.Should().Be(2, "the newer refresh is loaded for");
            overtakenServed.Should().BeFalse("the cache already serves the newer refresh, so the older one's rules must not be evaluated meanwhile");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AUserChangedWhileARefreshsStickyBucketsLoadGetsTheirOwnAssignments(bool merge)
    {
        var repository = new ControllableRepository();
        using var gate = new ManualResetEventSlim(false);
        var calls = 0;
        var stored = new global::GrowthBook.Services.InMemoryStickyBucketService();
        stored.SaveAssignments(new StickyAssignmentsDocument("id", "user-2", new Dictionary<string, string> { ["exp__0"] = "0" }));
        var stickyBuckets = Substitute.For<global::GrowthBook.Services.IStickyBucketService>();

        stickyBuckets.GetAllAssignments(Arg.Any<IEnumerable<string>>()).Returns(call =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                gate.Wait(TimeSpan.FromSeconds(10));
            }

            return stored.GetAllAssignments(call.Arg<IEnumerable<string>>());
        });

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            StickyBucketService = stickyBuckets
        });

        repository.Push(1, StickyExperimentFeature());
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();
        if (merge)
        {
            growthBook.MergeAttributes(new { id = "user-2" });
        }
        else
        {
            growthBook.UpdateAttributes(new { id = "user-2" });
        }

        gate.Set();

        SpinWait.SpinUntil(() => growthBook.Features.ContainsKey("feature"), TimeSpan.FromSeconds(5)).Should().BeTrue();
        growthBook.GetFeatureValue("feature", -2).Should().Be(0,
            "user-2 was assigned variation 0 before, and the refresh's load was made for user-1, so the weights alone would give 1");
    }

    [Fact]
    public void ALoggerThatThrowsDoesNotStopLaterRefreshesBeingInstalled()
    {
        var repository = new ControllableRepository();
        var calls = 0;
        var stickyBuckets = Substitute.For<global::GrowthBook.Services.IStickyBucketService>();

        stickyBuckets.GetAllAssignments(Arg.Any<IEnumerable<string>>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw new InvalidOperationException("store down");
            }

            return new Dictionary<string, StickyAssignmentsDocument>();
        });

        using var loggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder => builder.AddProvider(new ThrowingTwiceProvider()));
        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            StickyBucketService = stickyBuckets,
            LoggerFactory = loggerFactory
        });

        repository.Push(1, ExperimentFeatures(false));
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, TimeSpan.FromSeconds(5)).Should().BeTrue();

        repository.Push(2, ExperimentFeatures(true));

        SpinWait.SpinUntil(() => growthBook.IsOn("flag"), TimeSpan.FromSeconds(5)).Should().BeTrue(
            "one failed refresh must not leave the instance believing a refresh is still being installed");
    }

    private sealed class ThrowingTwiceProvider : Microsoft.Extensions.Logging.ILoggerProvider, Microsoft.Extensions.Logging.ILogger
    {
        private int _thrown;

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => this;

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning && exception != null && Interlocked.Increment(ref _thrown) <= 2)
            {
                throw new InvalidOperationException("logging sink down");
            }
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task ALoadOvertakenByARefreshReturnsOnceThatRefreshIsInstalled()
    {
        var repository = new ControllableRepository { Result = ExperimentFeatures(true) };
        using var secondGate = new ManualResetEventSlim(false);
        var calls = 0;
        var stickyBuckets = Substitute.For<global::GrowthBook.Services.IStickyBucketService>();

        stickyBuckets.GetAllAssignments(Arg.Any<IEnumerable<string>>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref calls) > 1)
            {
                secondGate.Wait(TimeSpan.FromSeconds(10));
            }

            return new Dictionary<string, StickyAssignmentsDocument>();
        });

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            FeatureRepository = repository,
            StickyBucketService = stickyBuckets
        });

        var load = Task.Run(() => growthBook.LoadFeaturesWithResult());
        repository.WaitUntilFetching().Should().BeTrue();

        repository.Push(1, ExperimentFeatures(false));
        SpinWait.SpinUntil(() => growthBook.Features.ContainsKey("flag"), TimeSpan.FromSeconds(5)).Should().BeTrue();

        repository.Push(2, ExperimentFeatures(true));
        repository.FinishFetch();

        load.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("the refresh the load gave way to is still loading its sticky buckets");

        secondGate.Set();
        (await load).Success.Should().BeTrue();

        growthBook.IsOn("flag").Should().BeTrue(
            "the load gave way to a newer refresh, so once it returns the instance holds that refresh rather than an older one");
    }

    [Fact]
    public async Task EveryInstanceSharingARepositorySeesTheRefresh()
    {
        var repository = CreateRepository(out var cache);

        var baseContext = new Context
        {
            Attributes = new JObject(),
            Features = FeatureSet(false),
            FeatureRepository = repository
        };

        using var factory = new GrowthBookFactory(baseContext);

        var first = factory.CreateForUser(new { id = "user-1" });
        var second = factory.CreateForUser(new { id = "user-2" });

        await cache.RefreshWith(FeatureSet(true));

        first.IsOn("flag").Should().BeTrue();
        second.IsOn("flag").Should().BeTrue("because the reference SDK pushes to every subscribed instance, not just the first");
    }

    [Fact]
    public async Task ARefreshDoesNotDisturbPerInstanceState()
    {
        var repository = CreateRepository(out var cache);

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1", country = "UA" }),
            Features = FeatureSet(false),
            ForcedVariations = new Dictionary<string, int> { ["some-experiment"] = 1 },
            FeatureRepository = repository
        });

        await cache.RefreshWith(FeatureSet(true));

        growthBook.Attributes["country"].Value<string>().Should().Be("UA", "because attributes belong to the instance, not to the payload");
        growthBook.ForcedVariations.Should().ContainKey("some-experiment");
    }

    /// <summary>
    /// Counts the handlers a source is still holding. Asserting on behavior alone cannot distinguish a
    /// disposed instance that unsubscribed from one that stayed registered and merely ignores the callback -
    /// and the difference is exactly the leak: a repository that lives for the process keeps every instance
    /// it ever pushed to alive.
    /// </summary>
    private static int HandlerCount(object source) =>
        ((System.Collections.ICollection)PrivateField(PrivateField(source, "_refreshSubscriptions"), "_handlers")).Count;

    private static object PrivateField(object source, string name) =>
        source.GetType().GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(source);

    [Fact]
    public async Task DisposingAnInstanceReleasesItFromTheRepository()
    {
        var repository = CreateRepository(out var cache);

        var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = FeatureSet(false),
            FeatureRepository = repository
        });

        HandlerCount(repository).Should().Be(1, "because the instance subscribed at construction");

        growthBook.Dispose();

        HandlerCount(repository).Should().Be(0,
            "because a repository that outlives its instances would otherwise hold every one of them alive for the life of the process");

        Func<Task> refresh = () => cache.RefreshWith(FeatureSet(true));

        await refresh.Should().NotThrowAsync();
    }

    /// <summary>
    /// The repository held each instance through its refresh handler, so a repository that outlives its instances
    /// kept alive every one nobody disposed, and went on copying every refresh into it.
    /// </summary>
    [Fact]
    public async Task AnInstanceNobodyDisposedIsNotKeptAliveByTheRepository()
    {
        var repository = CreateRepository(out var cache);
        var instance = CreateAndForget(repository);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        instance.IsAlive.Should().BeFalse("because nothing but the repository refers to the instance");
        HandlerCount(repository).Should().Be(1, "because the handler stays registered, holding the instance only weakly, until the next refresh");

        await cache.RefreshWith(FeatureSet(true));

        HandlerCount(repository).Should().Be(0, "because the first refresh after the instance was collected removes its handler");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateAndForget(FeatureRepository repository) =>
        new WeakReference(new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = FeatureSet(false),
            FeatureRepository = repository
        }));

    [Fact]
    public void DisposingOneOfSeveralInstancesLeavesTheOthersSubscribed()
    {
        var repository = CreateRepository(out _);

        var baseContext = new Context
        {
            Attributes = new JObject(),
            Features = FeatureSet(false),
            FeatureRepository = repository
        };

        using var factory = new GrowthBookFactory(baseContext);

        var first = factory.CreateForUser(new { id = "user-1" });
        using var second = factory.CreateForUser(new { id = "user-2" });

        HandlerCount(repository).Should().Be(2);

        first.Dispose();

        HandlerCount(repository).Should().Be(1, "because disposing one scoped instance must not detach the others");
    }

    [Fact]
    public async Task ASubscriberThatThrowsDoesNotStopTheOthers()
    {
        var cache = new InMemoryFeatureCache(cacheExpirationInSeconds: 60);
        var repository = new FeatureRepository(
            NullLogger<FeatureRepository>.Instance,
            cache,
            Substitute.For<IGrowthBookFeatureRefreshWorker>());

        var reachedSecond = false;

        using (((IFeatureRefreshSource)repository).SubscribeToRefresh(_ => throw new InvalidOperationException("subscriber blew up")))
        using (((IFeatureRefreshSource)repository).SubscribeToRefresh(_ => reachedSecond = true))
        {
            Func<Task> refresh = () => cache.RefreshWith(FeatureSet(true));

            await refresh.Should().NotThrowAsync("because a refresh must not fail on account of a subscriber");
        }

        reachedSecond.Should().BeTrue("because one bad subscriber cannot stop the rest from seeing the refresh");
    }

    [Fact]
    public async Task DisposingASubscriptionStopsThatHandlerOnly()
    {
        var cache = new InMemoryFeatureCache(cacheExpirationInSeconds: 60);
        var repository = new FeatureRepository(
            NullLogger<FeatureRepository>.Instance,
            cache,
            Substitute.For<IGrowthBookFeatureRefreshWorker>());

        var cancelledCount = 0;
        var remainingCount = 0;

        var cancelled = ((IFeatureRefreshSource)repository).SubscribeToRefresh(_ => cancelledCount++);
        using var remaining = ((IFeatureRefreshSource)repository).SubscribeToRefresh(_ => remainingCount++);

        await cache.RefreshWith(FeatureSet(true));

        cancelledCount.Should().Be(1);
        remainingCount.Should().Be(1);

        cancelled.Dispose();

        await cache.RefreshWith(FeatureSet(false));

        cancelledCount.Should().Be(1, "because the disposed subscription must not fire again");
        remainingCount.Should().Be(2);
    }

    [Fact]
    public void ARepositoryThatDoesNotSupportPushingStillWorks()
    {
        // A custom IGrowthBookFeatureRepository that predates IFeatureRefreshSource simply never pushes,
        // which is the behavior it has today. It must not fail to construct.
        var repository = Substitute.For<IGrowthBookFeatureRepository>();

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = FeatureSet(true),
            FeatureRepository = repository
        });

        growthBook.IsOn("flag").Should().BeTrue();
    }

    [Fact]
    public async Task TheCacheStillServesTheRefreshedFeaturesItself()
    {
        var repository = CreateRepository(out var cache);

        await cache.RefreshWith(FeatureSet(true));

        var served = await cache.GetFeatures();

        served.Should().ContainKey("flag");
        served["flag"].DefaultValue.Value<bool>().Should().BeTrue("because pushing to subscribers must not replace the cache's own job");
    }
    [Fact]
    public async Task DisposingOneInstanceLeavesTheFeaturesOfAnotherIntact()
    {
        var repository = CreateRepository(out var cache);

        var context = new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = FeatureSet(false),
            FeatureRepository = repository
        };

        using var survivor = new GrowthBook(context.Clone());
        var doomed = new GrowthBook(context.Clone());

        await cache.RefreshWith(FeatureSet(true));

        survivor.IsOn("flag").Should().BeTrue();
        doomed.IsOn("flag").Should().BeTrue();

        doomed.Dispose();

        survivor.Features.Should().ContainKey("flag",
            "because Dispose() clears the disposing instance's own features - every subscriber is handed the same dictionary, so adopting that reference would let one instance empty the map for all the others");
        survivor.IsOn("flag").Should().BeTrue();
    }

    [Fact]
    public void DisposingARepositoryDetachesItFromTheCache()
    {
        var repository = CreateRepository(out var cache);

        HandlerCount(cache).Should().Be(1, "because the repository subscribed to the cache at construction");

        repository.Dispose();

        HandlerCount(cache).Should().Be(0,
            "because a cache supplied on the Context outlives the repository - staying subscribed would keep fanning refreshes out to dead subscribers");
    }

    [Fact]
    public void DisposingAnInstanceDetachesTheRepositoryItOwnsFromItsCache()
    {
        var builtByTheInstance = new GrowthBook(new Context { ClientKey = "sdk-test", Features = FeatureSet(false) });
        var ownRepository = PrivateField(builtByTheInstance, "_featureRepository");
        var ownCache = PrivateField(ownRepository, "_cache");

        HandlerCount(ownCache).Should().Be(1, "because the repository the instance built subscribed to its cache");

        builtByTheInstance.Dispose();

        HandlerCount(ownCache).Should().Be(0, "because a repository the instance built is disposed with it");

        var callerOwned = CreateRepository(out var callerOwnedCache);

        using (new GrowthBook(new Context { Features = FeatureSet(false), FeatureRepository = callerOwned }))
        {
        }

        HandlerCount(callerOwnedCache).Should().Be(1,
            "because a repository supplied on the Context belongs to the caller and may be shared, so disposing one instance must not detach it");

        callerOwned.Dispose();
    }

    /// <summary>
    /// An API refresh and a streaming refresh can be in flight at once. The cache writes under a lock
    /// but fans out without one, so the two notifications can reach an instance in the opposite order
    /// to the writes. Arriving late, the older one would roll the instance back to definitions the
    /// cache has already replaced, and nothing would correct it until the next refresh.
    /// </summary>
    [Fact]
    public async Task ARefreshOvertakenOnItsWayToAnInstanceDoesNotRollItBack()
    {
        var repository = CreateRepository(out var cache);

        var parkFirstFanOut = new ManualResetEventSlim(false);
        var fanOutParked = new SemaphoreSlim(0);
        var remainingParks = 1;

        // Registered before the instance, so parking here holds the first refresh between the cache
        // write and the instance seeing it - the window the fix has to close.
        using var park = ((IFeatureRefreshSource)repository).SubscribeToRefresh(_ =>
        {
            if (Interlocked.Exchange(ref remainingParks, 0) == 1)
            {
                fanOutParked.Release();
                parkFirstFanOut.Wait(TimeSpan.FromSeconds(5));
            }
        });

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = FeatureSet(false),
            FeatureRepository = repository
        });

        var overtaken = Task.Run(() => cache.RefreshWith(FeatureSet(false)));
        fanOutParked.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("because the first refresh has to be in flight");

        await cache.RefreshWith(FeatureSet(true));
        growthBook.IsOn("flag").Should().BeTrue("because the second refresh reached the instance");

        parkFirstFanOut.Set();
        await overtaken;

        growthBook.IsOn("flag").Should().BeTrue(
            "because the refresh that lost the race is stale by the time it arrives and must be dropped, not installed");
    }

    /// <summary>
    /// A repository whose fetch finishes only when the test says so, and which can push a refresh in
    /// the meantime, so the order of the two is the test's to decide rather than the scheduler's.
    /// </summary>
    private sealed class ControllableRepository : IGrowthBookFeatureRepository, IFeatureRefreshSource
    {
        private readonly List<Action<FeatureRefresh>> _handlers = new List<Action<FeatureRefresh>>();
        private readonly ManualResetEventSlim _release = new ManualResetEventSlim(false);
        private readonly SemaphoreSlim _entered = new SemaphoreSlim(0);

        public IDictionary<string, Feature> Result { get; set; }

        public bool WaitUntilFetching() => _entered.Wait(TimeSpan.FromSeconds(5));

        public int Subscribers
        {
            get
            {
                lock (_handlers)
                {
                    return _handlers.Count;
                }
            }
        }

        public void FinishFetch() => _release.Set();

        public void Push(long version, IDictionary<string, Feature> features)
        {
            Action<FeatureRefresh>[] handlers;

            lock (_handlers)
            {
                handlers = _handlers.ToArray();
            }

            foreach (var handler in handlers)
            {
                handler(new FeatureRefresh(version, features));
            }
        }

        public IDisposable SubscribeToRefresh(Action<FeatureRefresh> handler)
        {
            lock (_handlers)
            {
                _handlers.Add(handler);
            }

            return new Unsubscriber(this, handler);
        }

        public Task<IDictionary<string, Feature>> GetFeatures(GrowthBookRetrievalOptions options = null, CancellationToken? cancellationToken = null)
        {
            _entered.Release();
            _release.Wait(TimeSpan.FromSeconds(5));

            return Task.FromResult(Result);
        }

        public Task<IDictionary<string, Feature>> GetFeaturesWithContext(Context context, GrowthBookRetrievalOptions options = null, CancellationToken? cancellationToken = null) =>
            GetFeatures(options, cancellationToken);

        public void Cancel() { }
        public bool HasIdenticalAssignment(string experimentKey, ExperimentAssignment assignment) => false;
        public void RecordAssignment(string experimentKey, ExperimentAssignment assignment) { }
        public bool IsAlreadyTracked(string trackingKey) => false;
        public void MarkAsTracked(string trackingKey) { }
        public bool TryMarkAsTracked(string trackingKey) => true;

        private sealed class Unsubscriber : IDisposable
        {
            private readonly ControllableRepository _owner;
            private readonly Action<FeatureRefresh> _handler;

            public Unsubscriber(ControllableRepository owner, Action<FeatureRefresh> handler)
            {
                _owner = owner;
                _handler = handler;
            }

            public void Dispose()
            {
                lock (_owner._handlers)
                {
                    _owner._handlers.Remove(_handler);
                }
            }
        }
    }

    /// <summary>
    /// A load that was already waiting on the API when a refresh arrived is holding definitions older
    /// than the ones now installed. Writing its result on completion would undo the refresh.
    /// </summary>
    [Fact]
    public async Task ALoadInFlightDoesNotOverwriteARefreshThatArrivedWhileItWaited()
    {
        var repository = new ControllableRepository { Result = FeatureSet(false) };

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = FeatureSet(false),
            FeatureRepository = repository
        });

        var load = Task.Run(() => growthBook.LoadFeaturesWithResult());
        repository.WaitUntilFetching().Should().BeTrue("because the load has to be waiting on the repository");

        repository.Push(1, FeatureSet(true));
        growthBook.IsOn("flag").Should().BeTrue("because the refresh reached the instance while the load waited");

        repository.FinishFetch();
        var result = await load;

        result.Success.Should().BeTrue("because the load itself did succeed");
        growthBook.IsOn("flag").Should().BeTrue(
            "because the load's result was already stale when it arrived and must not replace the newer definitions");
    }

    [Fact]
    public async Task ALoadStillInstallsItsResultWhenNoRefreshArrived()
    {
        var repository = new ControllableRepository { Result = FeatureSet(true) };

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = FeatureSet(false),
            FeatureRepository = repository
        });

        repository.FinishFetch();

        var result = await growthBook.LoadFeaturesWithResult();

        result.Success.Should().BeTrue();
        growthBook.IsOn("flag").Should().BeTrue("because nothing newer landed, so the load's result is the current one");
    }

    /// <summary>
    /// A repository that answers remote evaluations when the test says so, and can push a cache
    /// refresh in the meantime.
    /// </summary>
    private sealed class GatedRemoteRepository : IGrowthBookFeatureRepository, IFeatureRefreshSource
    {
        private readonly List<Action<FeatureRefresh>> _handlers = new List<Action<FeatureRefresh>>();
        private readonly SemaphoreSlim _entered = new SemaphoreSlim(0);

        private readonly TaskCompletionSource<IDictionary<string, Feature>> _evaluation =
            new TaskCompletionSource<IDictionary<string, Feature>>(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDictionary<string, Feature> SharedFeatures { get; set; } = FeatureSet(false);
        public IDictionary<string, Feature> RemoteFeatures { get; set; } = FeatureSet(true);

        public bool WaitUntilEvaluating() => _entered.Wait(TimeSpan.FromSeconds(5));
        public void FinishEvaluation() => _evaluation.TrySetResult(RemoteFeatures);

        public void Push(long version, IDictionary<string, Feature> features)
        {
            Action<FeatureRefresh>[] handlers;

            lock (_handlers)
            {
                handlers = _handlers.ToArray();
            }

            foreach (var handler in handlers)
            {
                handler(new FeatureRefresh(version, features));
            }
        }

        public IDisposable SubscribeToRefresh(Action<FeatureRefresh> handler)
        {
            lock (_handlers)
            {
                _handlers.Add(handler);
            }

            return new Unsubscriber(this, handler);
        }

        public Task<IDictionary<string, Feature>> GetFeatures(GrowthBookRetrievalOptions options = null, CancellationToken? cancellationToken = null) =>
            Task.FromResult(SharedFeatures);

        public Task<IDictionary<string, Feature>> GetFeaturesWithContext(Context context, GrowthBookRetrievalOptions options = null, CancellationToken? cancellationToken = null)
        {
            _entered.Release();

            return _evaluation.Task;
        }

        public void Cancel() { }
        public bool HasIdenticalAssignment(string experimentKey, ExperimentAssignment assignment) => false;
        public void RecordAssignment(string experimentKey, ExperimentAssignment assignment) { }
        public bool IsAlreadyTracked(string trackingKey) => false;
        public void MarkAsTracked(string trackingKey) { }
        public bool TryMarkAsTracked(string trackingKey) => true;

        private sealed class Unsubscriber : IDisposable
        {
            private readonly GatedRemoteRepository _owner;
            private readonly Action<FeatureRefresh> _handler;

            public Unsubscriber(GatedRemoteRepository owner, Action<FeatureRefresh> handler)
            {
                _owner = owner;
                _handler = handler;
            }

            public void Dispose()
            {
                lock (_owner._handlers)
                {
                    _owner._handlers.Remove(_handler);
                }
            }
        }
    }

    /// <summary>
    /// The cache is written under the worker's write lock and its subscribers are told afterwards. Told while the lock
    /// was held, a subscriber that refreshed again from its handler waited on a lock its own caller was holding.
    /// </summary>
    [Fact]
    public void ASubscriberThatRefreshesFromItsHandlerDoesNotDeadlock()
    {
        var cache = new InMemoryFeatureCache(cacheExpirationInSeconds: 60);
        var http = new CountingHandler();
        using var worker = new FeatureRefreshWorker(
            NullLogger<FeatureRefreshWorker>.Instance,
            new HandlerHttpClientFactory(http),
            new GrowthBookConfigurationOptions { ApiHost = "https://growthbook.test", ClientKey = "sdk-test" },
            cache);

        var nested = 0;

        using var subscription = cache.SubscribeToRefresh(_ =>
        {
            if (Interlocked.Increment(ref nested) == 1)
            {
                worker.RefreshCacheFromApi().GetAwaiter().GetResult();
            }
        });

        var outer = Task.Run(() => worker.RefreshCacheFromApi());

        outer.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("a refresh made from a subscriber must not wait on its caller's lock");
        http.Requests.Should().Be(2, "the subscriber's own refresh went through as well");
    }

    /// <summary>
    /// An instance that can evaluate remotely answers from its own remote result, never from shared definitions, and
    /// that holds before its first result arrives too. A push accepted in that gap stayed if the remote load failed.
    /// </summary>
    [Fact]
    public void ASharedRefreshBeforeTheFirstRemoteResultIsIgnored()
    {
        var repository = new GatedRemoteRepository();

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = FeatureSet(false),
            RemoteEval = true,
            ClientKey = "sdk-key",
            ApiHost = "https://api.example.test",
            FeatureRepository = repository
        });

        repository.Push(1, FeatureSet(true));

        growthBook.IsOn("flag").Should().BeFalse("the shared definitions are not this user's remote answer");
    }

    /// <summary>
    /// A refresh can reach an instance the moment it subscribes, before its constructor has finished. The guard that
    /// keeps a remotely evaluated instance off shared refreshes has to be in place by then.
    /// </summary>
    [Fact]
    public void ARefreshArrivingAsTheInstanceSubscribesIsIgnoredWhenItEvaluatesRemotely()
    {
        var repository = new PushOnSubscribeRepository(FeatureSet(true));

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = FeatureSet(false),
            RemoteEval = true,
            ClientKey = "sdk-key",
            ApiHost = "https://api.example.test",
            FeatureRepository = repository
        });

        repository.Pushed.Should().BeTrue("the refresh has to reach the instance while it subscribes");
        growthBook.IsOn("flag").Should().BeFalse("the shared definitions are not this user's remote answer");
    }

    /// <summary>
    /// Pushes a refresh to each handler as it subscribes, as a shared repository can when a refresh lands at that moment.
    /// </summary>
    private sealed class PushOnSubscribeRepository : IGrowthBookFeatureRepository, IFeatureRefreshSource
    {
        private readonly IDictionary<string, Feature> _pushed;

        public PushOnSubscribeRepository(IDictionary<string, Feature> pushed) => _pushed = pushed;

        public bool Pushed { get; private set; }

        public IDisposable SubscribeToRefresh(Action<FeatureRefresh> handler)
        {
            handler(new FeatureRefresh(1, _pushed));
            Pushed = true;

            return new NoUnsubscribe();
        }

        public Task<IDictionary<string, Feature>> GetFeatures(GrowthBookRetrievalOptions options = null, CancellationToken? cancellationToken = null) =>
            new TaskCompletionSource<IDictionary<string, Feature>>().Task;

        public Task<IDictionary<string, Feature>> GetFeaturesWithContext(Context context, GrowthBookRetrievalOptions options = null, CancellationToken? cancellationToken = null) =>
            new TaskCompletionSource<IDictionary<string, Feature>>().Task;

        public void Cancel() { }
        public bool HasIdenticalAssignment(string experimentKey, ExperimentAssignment assignment) => false;
        public void RecordAssignment(string experimentKey, ExperimentAssignment assignment) { }
        public bool IsAlreadyTracked(string trackingKey) => false;
        public void MarkAsTracked(string trackingKey) { }
        public bool TryMarkAsTracked(string trackingKey) => true;

        private sealed class NoUnsubscribe : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class CountingHandler : System.Net.Http.HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);

            return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent(@"{ ""features"": { ""flag"": { ""defaultValue"": true } } }", System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class HandlerHttpClientFactory : HttpClientFactory
    {
        private readonly System.Net.Http.HttpMessageHandler _handler;

        public HandlerHttpClientFactory(System.Net.Http.HttpMessageHandler handler) => _handler = handler;

        protected internal override System.Net.Http.HttpClient CreateClient(Func<System.Net.Http.HttpClient, System.Net.Http.HttpClient> configure) =>
            configure(new System.Net.Http.HttpClient(_handler, disposeHandler: false));
    }

    /// <summary>
    /// A remote evaluation answers a question about this instance's attributes. A refresh from the
    /// shared cache is a different, less specific answer, so it must not cause the remote result to
    /// be thrown away - the instance would be left evaluating the shared map for a user it has
    /// already evaluated specifically.
    /// </summary>
    [Fact]
    public void ACacheRefreshDoesNotDiscardACompletedRemoteEvaluation()
    {
        var repository = new GatedRemoteRepository();

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            RemoteEval = true,
            ClientKey = "sdk-key",
            ApiHost = "https://api.example.test",
            FeatureRepository = repository
        });

        // An attribute change starts a remote evaluation for this user. Through UpdateAttributes
        // rather than the property, which is where the trigger lives.
        growthBook.UpdateAttributes(new { id = "user-2" });
        repository.WaitUntilEvaluating().Should().BeTrue("the remote evaluation has to be in flight");

        // A shared cache refresh lands while it is still running.
        repository.Push(1, FeatureSet(false));

        repository.FinishEvaluation();

        var deadline = DateTime.UtcNow.AddSeconds(5);

        while (DateTime.UtcNow < deadline && !growthBook.IsOn("flag"))
        {
            Thread.Sleep(10);
        }

        growthBook.IsOn("flag").Should().BeTrue(
            "the remote result is this user's own answer - a shared refresh is not a newer one, so it must not discard it");
    }

    /// <summary>
    /// The same for an explicit load. Ordering it against the shared refreshes would throw the remote
    /// answer away whenever one landed while the load was waiting, and still report success.
    /// </summary>
    [Fact]
    public async Task ACacheRefreshDoesNotDiscardALoadedRemoteEvaluation()
    {
        var repository = new GatedRemoteRepository();

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = FeatureSet(false),
            RemoteEval = true,
            ClientKey = "sdk-key",
            ApiHost = "https://api.example.test",
            FeatureRepository = repository
        });

        var load = growthBook.LoadFeaturesWithResult();

        repository.WaitUntilEvaluating().Should().BeTrue("the remote evaluation has to be in flight");

        repository.Push(1, FeatureSet(false));

        repository.FinishEvaluation();

        var result = await load;

        result.Success.Should().BeTrue();

        growthBook.IsOn("flag").Should().BeTrue(
            "the load asked for this user's own answer, and a shared refresh arriving meanwhile is not a newer version of it");
    }

    /// <summary>
    /// Remote evaluation is configured but the repository has nothing to evaluate with, so a context
    /// read is answered from the shared cache. Treating that as this user's own result would make the
    /// instance ignore every later refresh, which is the one thing this change exists to deliver.
    /// </summary>
    [Fact]
    public void AFallbackCacheReadDoesNotSilenceLaterRefreshes()
    {
        var repository = new FallbackReadRepository();

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JObject.FromObject(new { id = "user-1" }),
            Features = FeatureSet(false),
            RemoteEval = true,
            ClientKey = "sdk-key",
            ApiHost = "https://api.example.test",
            FeatureRepository = repository
        });

        growthBook.UpdateAttributes(new { id = "user-2" });

        repository.WaitUntilRead().Should().BeTrue("the attribute change has to reach the repository");

        repository.Push(1, FeatureSet(true));

        growthBook.IsOn("flag").Should().BeTrue(
            "the instance never received a remote answer of its own, so it still belongs to the shared set");
    }

    [Fact]
    public void ARepositoryReportsWhetherItCanActuallyEvaluateRemotely()
    {
        var withoutService = CreateRepository(out _);

        var withService = new FeatureRepository(
            NullLogger<FeatureRepository>.Instance,
            new InMemoryFeatureCache(cacheExpirationInSeconds: 60),
            Substitute.For<IGrowthBookFeatureRefreshWorker>(),
            Substitute.For<IRemoteEvaluationService>());

        withoutService.CanEvaluateRemotely.Should().BeFalse(
            "without a service it answers a context read from the cache, which is not a remote evaluation");

        withService.CanEvaluateRemotely.Should().BeTrue();
    }

    /// <summary>
    /// A repository that has remote evaluation configured but unavailable, which is what
    /// <see cref="FeatureRepository"/> is when it was given no <see cref="IRemoteEvaluationService"/>.
    /// </summary>
    private sealed class FallbackReadRepository : IGrowthBookFeatureRepository, IFeatureRefreshSource, IRemoteEvaluationCapability
    {
        private readonly List<Action<FeatureRefresh>> _handlers = new List<Action<FeatureRefresh>>();
        private readonly SemaphoreSlim _read = new SemaphoreSlim(0);

        public IDictionary<string, Feature> SharedFeatures { get; set; } = FeatureSet(false);

        public bool CanEvaluateRemotely => false;

        public bool WaitUntilRead() => _read.Wait(TimeSpan.FromSeconds(5));

        public void Push(long version, IDictionary<string, Feature> features)
        {
            Action<FeatureRefresh>[] handlers;

            lock (_handlers)
            {
                handlers = _handlers.ToArray();
            }

            foreach (var handler in handlers)
            {
                handler(new FeatureRefresh(version, features));
            }
        }

        public IDisposable SubscribeToRefresh(Action<FeatureRefresh> handler)
        {
            lock (_handlers)
            {
                _handlers.Add(handler);
            }

            return new Unsubscriber(this, handler);
        }

        public Task<IDictionary<string, Feature>> GetFeatures(GrowthBookRetrievalOptions options = null, CancellationToken? cancellationToken = null) =>
            Task.FromResult(SharedFeatures);

        public Task<IDictionary<string, Feature>> GetFeaturesWithContext(Context context, GrowthBookRetrievalOptions options = null, CancellationToken? cancellationToken = null)
        {
            _read.Release();

            return Task.FromResult(SharedFeatures);
        }

        public void Cancel() { }
        public bool HasIdenticalAssignment(string experimentKey, ExperimentAssignment assignment) => false;
        public void RecordAssignment(string experimentKey, ExperimentAssignment assignment) { }
        public bool IsAlreadyTracked(string trackingKey) => false;
        public void MarkAsTracked(string trackingKey) { }
        public bool TryMarkAsTracked(string trackingKey) => true;

        private sealed class Unsubscriber : IDisposable
        {
            private readonly FallbackReadRepository _owner;
            private readonly Action<FeatureRefresh> _handler;

            public Unsubscriber(FallbackReadRepository owner, Action<FeatureRefresh> handler)
            {
                _owner = owner;
                _handler = handler;
            }

            public void Dispose()
            {
                lock (_owner._handlers)
                {
                    _owner._handlers.Remove(_handler);
                }
            }
        }
    }
}
