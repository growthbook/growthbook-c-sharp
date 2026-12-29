using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using GrowthBook.Api;
using GrowthBook.Extensions;
using GrowthBook.Evaluation;
using GrowthBook.Providers;
using GrowthBook.Services;
using GrowthBook.Utilities;
using GrowthBook.Exceptions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GrowthBook
{
    /// <summary>
    /// This is the C# client library for GrowthBook, the open-source
    //  feature flagging and A/B testing platform.
    //  More info at https://www.growthbook.io
    /// </summary>
    public class GrowthBook : IGrowthBook, IDisposable
    {
        private readonly bool _qaMode;
        private readonly Dictionary<string, ExperimentAssignment> _assigned;
        private readonly ConcurrentDictionary<string, byte> _tracked;
        private Action<Experiment, ExperimentResult> _trackingCallback;
        private bool _disposedValue;
        private readonly IConditionEvaluationProvider _conditionEvaluator;
        private readonly FeatureEvaluationProvider _featureEvaluator;
        private readonly ExperimentEvaluationProvider _experimentEvaluator;
        private readonly IGrowthBookFeatureRepository _featureRepository;
        private readonly bool _ownsFeatureRepository;
        private readonly IStickyBucketService _stickyBucketService;
        private readonly IDictionary<string, StickyAssignmentsDocument> _stickyBucketAssignmentDocs;
        private readonly ILogger<GrowthBook> _logger;
        private readonly JObject _savedGroups;
        private readonly ILoggerFactory _loggerFactory;
        private readonly bool _ownsLoggerFactory;
        private readonly IDisposable _refreshSubscription;
        private readonly bool _canEvaluateRemotely;
        private readonly object _featuresLock = new object();
        private long _installedRefreshVersion;
        private long _newestRefreshVersion;
        private FeatureRefresh _pendingRefresh;
        private FeatureRefresh _installingRefresh;
        private bool _installingPendingRefreshes;
        private bool _refreshesStopped;

        [ThreadStatic]
        private static GrowthBook t_installingRefreshesOf;

        internal TimeSpan RefreshesStopTimeout { get; set; } = TimeSpan.FromSeconds(5);
        private Task _pendingRefreshesInstalled = Task.CompletedTask;
        private long _remoteEvaluationSequence;
        private long _publishedRemoteEvaluation;
        private readonly Context _context;

        /// <summary>
        /// Whether there is anywhere to fetch features from at all.
        /// </summary>
        private readonly bool _canFetchFeatures;
        private JObject _previousAttributes;
        private IDictionary<string, int> _previousForcedVariations;
        private volatile IList<string> _remoteGroupIds;
        private int _warnedMissingRemoteGroupIds;
        private readonly List<Action<Experiment, ExperimentResult>> _subscribers
            = new List<Action<Experiment, ExperimentResult>>();
        private readonly List<Func<Experiment, ExperimentResult, Task>> _asyncSubscribers
            = new List<Func<Experiment, ExperimentResult, Task>>();

        /// <summary>
        /// Creates a new GrowthBook instance from the passed context.
        /// </summary>
        /// <param name="context">The GrowthBook Context object.</param>
        public GrowthBook(Context context)
        {
            ValidateRemoteEvaluationConfiguration(context);

            _context = context;
            _canFetchFeatures = context.FeatureRepository != null || !string.IsNullOrWhiteSpace(context.ClientKey);
            Enabled = context.Enabled;
            Attributes = context.Attributes;
            _remoteGroupIds = context.RemoteGroupIds?.ToList();
            Url = context.Url;
            Features = context.Features?.ToDictionary(k => k.Key, v => v.Value) ?? new Dictionary<string, Feature>();
            Experiments = context.Experiments ?? new List<Experiment>();
            ForcedVariations = context.ForcedVariations;

            _qaMode = context.QaMode;
            _trackingCallback = context.TrackingCallback;
            _assigned = new Dictionary<string, ExperimentAssignment>();
            _tracked = new ConcurrentDictionary<string, byte>();
            _stickyBucketService = context.StickyBucketService;
            _stickyBucketAssignmentDocs = context.StickyBucketAssignmentDocs is null
                ? new ConcurrentDictionary<string, StickyAssignmentsDocument>()
                : new ConcurrentDictionary<string, StickyAssignmentsDocument>(context.StickyBucketAssignmentDocs);
            _savedGroups = context.SavedGroups;
            _previousAttributes = context.Attributes?.DeepClone() as JObject;
            _previousForcedVariations = context.ForcedVariations?.ToDictionary(k => k.Key, v => v.Value);


            var config = new GrowthBookConfigurationOptions
            {
                ApiHost = context.ApiHost ?? "https://cdn.growthbook.io",
                CacheExpirationInSeconds = 60,
                ClientKey = context.ClientKey,
                DecryptionKey = context.DecryptionKey,
                PreferServerSentEvents = true
            };

            // If they didn't want to include a logger factory, just create a basic one that will
            // create disabled loggers by default so we don't force a particular logging provider
            // or logs on the user if they chose the defaults.

            if (context.LoggerFactory != null)
            {
                _loggerFactory = context.LoggerFactory;
                _ownsLoggerFactory = false;
            }
            else
            {
                _loggerFactory = LoggerFactory.Create(builder => { });
                _ownsLoggerFactory = true;
            }

            _logger = _loggerFactory.CreateLogger<GrowthBook>();
            var conditionEvaluatorLogger = _loggerFactory.CreateLogger<ConditionEvaluationProvider>();

            _conditionEvaluator = new ConditionEvaluationProvider(conditionEvaluatorLogger);
            _experimentEvaluator = new ExperimentEvaluationProvider(
                _loggerFactory.CreateLogger<ExperimentEvaluationProvider>(),
                _conditionEvaluator);
            _featureEvaluator = new FeatureEvaluationProvider(
                _loggerFactory.CreateLogger<FeatureEvaluationProvider>(),
                _conditionEvaluator);

            _featureEvaluator.ExperimentEvaluator = _experimentEvaluator;
            _experimentEvaluator.FeatureEvaluator = _featureEvaluator;

            ApplyEncryptedFeatures(context);
            RefreshStickyBuckets();

            if (context.FeatureRepository != null)
            {
                _featureRepository = context.FeatureRepository;
            }
            else
            {
                _ownsFeatureRepository = true;

                var featureCache = context.FeatureCache ?? new InMemoryFeatureCache(cacheExpirationInSeconds: config.CacheExpirationInSeconds);
                var httpClientFactory = new HttpClientFactory(requestTimeoutInSeconds: 60);

                var featureRefreshLogger = _loggerFactory.CreateLogger<FeatureRefreshWorker>();
                var featureRepositoryLogger = _loggerFactory.CreateLogger<FeatureRepository>();

                var featureRefreshWorker = new FeatureRefreshWorker(featureRefreshLogger, httpClientFactory, config, featureCache);

                IRemoteEvaluationService remoteEvaluationService = null;
                if (context.RemoteEval)
                {
                    var remoteEvaluationLogger = _loggerFactory.CreateLogger<RemoteEvaluationService>();
                    remoteEvaluationService = new RemoteEvaluationService(remoteEvaluationLogger, httpClientFactory);
                }

                _featureRepository = new FeatureRepository(featureRepositoryLogger, featureCache, featureRefreshWorker, remoteEvaluationService);
            }

            _canEvaluateRemotely = CanRepositoryEvaluateRemotely();

            if (_featureRepository is IFeatureRefreshSource refreshSource)
            {
                _refreshSubscription = SubscribeToRefreshWeakly(refreshSource, this);
            }
        }

        /// <summary>
        /// Subscribes an instance to refreshes through a weak reference, so a repository that outlives it does not
        /// keep alive an instance nobody disposed. The handler removes itself at the first refresh after the
        /// instance was collected.
        /// </summary>
        private static IDisposable SubscribeToRefreshWeakly(IFeatureRefreshSource source, GrowthBook instance)
        {
            var target = new WeakReference<GrowthBook>(instance);
            IDisposable subscription = null;

            subscription = source.SubscribeToRefresh(refresh =>
            {
                if (target.TryGetTarget(out var growthBook))
                {
                    growthBook.OnFeaturesRefreshed(refresh);
                }
                else
                {
                    subscription?.Dispose();
                }
            });

            return subscription;
        }

        private bool CanRepositoryEvaluateRemotely()
        {
            if (!_context.RemoteEval)
            {
                return false;
            }

            if (_featureRepository is IRemoteEvaluationCapability capability)
            {
                return capability.CanEvaluateRemotely;
            }

            return true;
        }

        private void OnFeaturesRefreshed(FeatureRefresh refresh)
        {
            if (_disposedValue || refresh?.Features is null)
            {
                return;
            }

            lock (_featuresLock)
            {
                if (_refreshesStopped || !IsWorthInstalling(refresh))
                {
                    return;
                }

                _newestRefreshVersion = Math.Max(_newestRefreshVersion, refresh.Version);

                if (_stickyBucketService != null)
                {
                    if (_pendingRefresh is null || refresh.Version > _pendingRefresh.Version)
                    {
                        _pendingRefresh = refresh;
                    }

                    if (!_installingPendingRefreshes)
                    {
                        _installingPendingRefreshes = true;
                        _pendingRefreshesInstalled = Task.Run(InstallPendingRefreshes);
                    }

                    return;
                }
            }

            if (TryInstallRefresh(refresh))
            {
                LogRefreshAdopted(refresh);
            }
        }

        /// <summary>
        /// Loads the sticky bucket assignments of the newest pending refresh and then installs it, until none is
        /// pending. One runs at a time per instance, so refreshes arriving meanwhile cost one load, not one each.
        /// A refresh overtaken during its load is not installed, and the newer one is loaded for, so that assignments
        /// saved meanwhile reach it. Overtaken again, the newest is installed on that load, unless the load brought
        /// assignments but not all it needs, so refreshes arriving faster than the service answers, or while it fails,
        /// cannot postpone installing indefinitely.
        /// </summary>
        private void InstallPendingRefreshes()
        {
            var drained = false;
            var loadedAfterOvertaken = false;
            var outerInstallation = t_installingRefreshesOf;
            t_installingRefreshesOf = this;

            try
            {
                while (true)
                {
                    FeatureRefresh refresh;

                    lock (_featuresLock)
                    {
                        refresh = _refreshesStopped ? null : _pendingRefresh;
                        _pendingRefresh = null;
                        _installingRefresh = refresh;

                        if (refresh is null)
                        {
                            _installingPendingRefreshes = false;
                            drained = true;

                            return;
                        }
                    }

                    IList<string> loaded = null;

                    try
                    {
                        loaded = RefreshStickyBuckets(refresh.Features, Experiments);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Could not load sticky bucket assignments for the refreshed features");
                    }

                    var installed = false;

                    try
                    {
                        lock (_featuresLock)
                        {
                            _installingRefresh = null;

                            if (_refreshesStopped)
                            {
                                continue;
                            }

                            // The cache already serves a refresh that arrived during the load.
                            if (_pendingRefresh?.Version > refresh.Version)
                            {
                                if (!loadedAfterOvertaken || (loaded != null && !AreLoadedFor(loaded, _pendingRefresh.Features)))
                                {
                                    loadedAfterOvertaken = true;

                                    continue;
                                }

                                refresh = _pendingRefresh;
                                _pendingRefresh = null;
                            }

                            loadedAfterOvertaken = false;
                            installed = TryInstallRefresh(refresh);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Could not install the refreshed features");
                    }

                    if (installed)
                    {
                        LogRefreshAdopted(refresh);
                    }
                }
            }
            finally
            {
                t_installingRefreshesOf = outerInstallation;

                if (!drained)
                {
                    lock (_featuresLock)
                    {
                        _installingRefresh = null;
                        _installingPendingRefreshes = !_refreshesStopped && _pendingRefresh != null;

                        if (_installingPendingRefreshes)
                        {
                            _pendingRefreshesInstalled = Task.Run(InstallPendingRefreshes);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Stops installing pushed refreshes and waits for a sticky bucket load in flight, so the service is not used
        /// after the instance is disposed and its state is not cleared under the installation. Called from the load
        /// itself, through the service, it cannot wait for it, and the load installs nothing once it returns. A load
        /// that outlasts <see cref="RefreshesStopTimeout"/> is not waited for any longer, so a stalled service cannot
        /// hold up disposing indefinitely; it is logged, and the load still installs nothing once it returns.
        /// </summary>
        private void StopInstallingRefreshes()
        {
            Task installing;

            lock (_featuresLock)
            {
                _refreshesStopped = true;
                _pendingRefresh = null;
                installing = _installingPendingRefreshes ? _pendingRefreshesInstalled : null;
            }

            if (installing != null && t_installingRefreshesOf != this)
            {
                bool finished;

                try
                {
                    finished = installing.Wait(RefreshesStopTimeout);
                }
                catch (AggregateException)
                {
                    // The installation logs its own failures; disposing goes on regardless.
                    finished = true;
                }

                if (!finished)
                {
                    try
                    {
                        _logger.LogWarning("Disposing without waiting any longer for a sticky bucket service call still running after {Timeout}", RefreshesStopTimeout);
                    }
                    catch (Exception)
                    {
                        // A failing logger must not keep the rest of the instance from being disposed.
                    }
                }
            }
        }

        /// <summary>
        /// Whether the sticky bucket assignments just loaded include every one the features need for the current
        /// attributes.
        /// </summary>
        /// <remarks>Needs <see cref="_featuresLock"/> held.</remarks>
        private bool AreLoadedFor(IList<string> loaded, IDictionary<string, Feature> features)
        {
            return ExperimentUtilities.DeriveIdentifierAttributes(features, Experiments, Attributes ?? new JObject()).All(loaded.Contains);
        }

        /// <summary>
        /// Loads the sticky bucket assignments after the attributes changed, for the features installed and for those
        /// of a pushed refresh whose assignments are being loaded, possibly for the previous attributes.
        /// </summary>
        private void RefreshStickyBucketsForChangedAttributes()
        {
            FeatureRefresh installing;

            lock (_featuresLock)
            {
                installing = _installingRefresh;
            }

            RefreshStickyBuckets();

            if (installing != null)
            {
                RefreshStickyBuckets(installing.Features, Experiments);
            }
        }

        private Task PendingRefreshesInstalled()
        {
            lock (_featuresLock)
            {
                return _installingPendingRefreshes ? _pendingRefreshesInstalled : Task.CompletedTask;
            }
        }

        private bool TryInstallRefresh(FeatureRefresh refresh)
        {
            lock (_featuresLock)
            {
                if (_refreshesStopped || !IsWorthInstalling(refresh))
                {
                    return false;
                }

                _installedRefreshVersion = refresh.Version;

                // Every subscriber is handed the same dictionary, and Dispose() clears Features. Adopting the
                // pushed reference directly would let one instance being disposed empty the map for all the
                // others still using it.
                Features = new Dictionary<string, Feature>(refresh.Features);

                return true;
            }
        }

        private void LogRefreshAdopted(FeatureRefresh refresh)
        {
            _logger.LogDebug("Adopted '{FeatureCount}' refreshed feature(s) pushed from the repository", refresh.Features.Count);
        }

        /// <remarks>Needs <see cref="_featuresLock"/> held.</remarks>
        private bool IsWorthInstalling(FeatureRefresh refresh)
        {
            if (_canEvaluateRemotely || _publishedRemoteEvaluation > 0)
            {
                _logger.LogDebug("Ignored a shared refresh: this instance is evaluated remotely");

                return false;
            }

            // Refreshes are fanned out without a lock, so one can overtake another on its way here.
            // The later arrival of the two is only worth installing if it is also the newer one.
            if (refresh.Version <= _installedRefreshVersion)
            {
                _logger.LogDebug("Discarded a refresh at version '{Version}', already at '{InstalledVersion}'", refresh.Version, _installedRefreshVersion);

                return false;
            }

            return true;
        }

        /// <summary>
        /// Installs the result of a load that started while <paramref name="startedAtVersion"/> was the
        /// newest refresh installed. A refresh that arrived since is newer than anything the load was
        /// waiting on, so the load's result is dropped rather than rolling the instance back.
        /// </summary>
        private bool TryInstallLoadedFeatures(IDictionary<string, Feature> features, long startedAtVersion)
        {
            lock (_featuresLock)
            {
                if (_newestRefreshVersion != startedAtVersion)
                {
                    return false;
                }

                Features = features;

                return true;
            }
        }

        private bool TryInstallRemoteEvaluation(IDictionary<string, Feature> features, long sequence)
        {
            lock (_featuresLock)
            {
                if (sequence <= _publishedRemoteEvaluation)
                {
                    return false;
                }

                _publishedRemoteEvaluation = sequence;

                Features = features;

                return true;
            }
        }

        private long CurrentRefreshVersion()
        {
            lock (_featuresLock)
            {
                return _newestRefreshVersion;
            }
        }

        /// <summary>
        /// Loads the user's sticky assignments from the service, as <c>refreshStickyBuckets</c> does in the JavaScript
        /// SDK: when the instance is built, when features are loaded, and when the attributes change. <see cref="Run"/>
        /// loads them for the experiment it is given.
        /// </summary>
        /// <remarks>
        /// Merged into the documents held rather than replacing them: those handed over on the context may not be in
        /// the service, and an assignment saved while the service was being read is not in its answer. What is held
        /// takes precedence, as when an assignment is saved. A service that cannot be read leaves them as they are.
        /// </remarks>
        private void RefreshStickyBuckets() => RefreshStickyBuckets(Features, Experiments);

        /// <returns>The identifiers whose assignments the features need, now loaded; null if the service was not read.</returns>
        private IList<string> RefreshStickyBuckets(IDictionary<string, Feature> features, IList<Experiment> experiments)
        {
            if (_stickyBucketService is null)
            {
                return null;
            }

            var identifiers = ExperimentUtilities.DeriveIdentifierAttributes(features, experiments, Attributes ?? new JObject()).ToList();

            if (identifiers.Count == 0)
            {
                return identifiers;
            }

            IDictionary<string, StickyAssignmentsDocument> stored;

            try
            {
                stored = _stickyBucketService.GetAllAssignments(identifiers);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not load sticky bucket assignments, keeping the ones already held");

                return null;
            }

            if (stored is null)
            {
                return null;
            }

            lock (_stickyBucketAssignmentDocs)
            {
                foreach (var identifier in identifiers)
                {
                    if (!stored.TryGetValue(identifier, out var fromService) || fromService is null)
                    {
                        continue;
                    }

                    var assignments = new Dictionary<string, string>(fromService.Assignments ?? new Dictionary<string, string>());

                    if (_stickyBucketAssignmentDocs.TryGetValue(identifier, out var held) && held?.Assignments != null)
                    {
                        foreach (var assignment in held.Assignments)
                        {
                            assignments[assignment.Key] = assignment.Value;
                        }
                    }

                    _stickyBucketAssignmentDocs[identifier] = new StickyAssignmentsDocument(fromService.AttributeName, fromService.AttributeValue, assignments);
                }
            }

            return identifiers;
        }

        private void ApplyEncryptedFeatures(Context context)
        {
            if (string.IsNullOrWhiteSpace(context.EncryptedFeatures))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(context.DecryptionKey))
            {
                throw new ArgumentException($"{nameof(Context.EncryptedFeatures)} was supplied without a {nameof(Context.DecryptionKey)} to decrypt it with", nameof(context));
            }

            _logger.LogInformation("Context contained encrypted features, decrypting them now");

            var decryptedFeaturesJson = context.EncryptedFeatures.DecryptWith(context.DecryptionKey);

            try
            {
                Features = JsonConvert.DeserializeObject<Dictionary<string, Feature>>(decryptedFeaturesJson, JsonUtilities.PayloadSettings)
                    ?? new Dictionary<string, Feature>();
            }
            catch (Exception ex)
            {
                throw new DecryptionException("The decrypted value was not a valid feature payload", ex);
            }

            _logger.LogInformation("Decrypted '{FeatureCount}' feature(s) from the context", Features.Count);
        }

        /// <summary>
        /// Arbitrary JSON object containing user and request attributes.
        /// </summary>
        public JObject Attributes { get; set; }

        /// <summary>
        /// Dictionary of the currently loaded feature objects.
        /// </summary>
        public IDictionary<string, Feature> Features { get; set; }

        /// <summary>
        /// The currently loaded experiments (separate from features).
        /// </summary>
        public IList<Experiment> Experiments { get; set; }

        /// <summary>
        /// Listing of specific experiments to always assign a specific variation (used for QA).
        /// </summary>
        public IDictionary<string, int> ForcedVariations { get; set; }

        /// <summary>
        /// The URL of the current page.
        /// </summary>
        public string Url { get; set; }

        /// <summary>
        ///  Switch to globally disable all experiments. Default true.
        /// </summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// Helper function used to cleanup object state.
        /// </summary>
        /// <param name="disposing">If true, dispose of large objects.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (!_disposedValue)
            {
                if (disposing)
                {
                    StopInstallingRefreshes();
                    Attributes = null;
                    Features.Clear();
                    ForcedVariations = null;
                    _trackingCallback = null;
                    _assigned.Clear();
                    _tracked.Clear();
                    _subscribers.Clear();
                    _asyncSubscribers.Clear();
                    _refreshSubscription?.Dispose();
                    _featureRepository.Cancel();

                    // A repository supplied on the Context belongs to the caller and may be shared with
                    // other instances, so only one this instance built is disposed here.
                    if (_ownsFeatureRepository && _featureRepository is IDisposable disposableRepository)
                    {
                        disposableRepository.Dispose();
                    }

                    if (_ownsLoggerFactory && _loggerFactory is IDisposable disposableFactory)
                    {
                        disposableFactory.Dispose();
                    }
                }
                _disposedValue = true;
            }
        }

        /// <summary>
        /// Called to dispose of this object's data.
        /// </summary>
        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// GrowthBook function to dispose of object data. Alias for Dispose().
        /// </summary>
        public void Destroy()
        {
            Dispose();
        }

        /// <summary>
        /// Updates user attributes from an IDictionary for singleton usage pattern.
        /// </summary>
        /// <param name="attributes">New user attributes as IDictionary</param>
        public void UpdateAttributes(IDictionary<string, object> attributes)
        {
            var newAttributes = attributes != null ? JObject.FromObject(attributes) : new JObject();

            if (_context.RemoteEval && ShouldTriggerRemoteEvaluation(newAttributes))
            {
                TriggerRemoteEvaluationAsync(newAttributes).ConfigureAwait(false);
            }

            Attributes = newAttributes;
            _previousAttributes = newAttributes?.DeepClone() as JObject;

            if (attributes != null)
            {
                Attributes = JObject.FromObject(attributes);
                _logger?.LogDebug("Updated attributes with {Count} properties", attributes.Count);
            }
            else
            {
                Attributes = new JObject();
                _logger?.LogDebug("Cleared attributes");
            }

            RefreshStickyBucketsForChangedAttributes();
        }

        /// <summary>
        /// Updates user attributes from an anonymous object for singleton usage pattern.
        /// </summary>
        /// <param name="attributes">New user attributes as anonymous object</param>
        public void UpdateAttributes(object attributes)
        {
            var newAttributes = attributes != null ? JObject.FromObject(attributes) : new JObject();

            if (_context.RemoteEval && ShouldTriggerRemoteEvaluation(newAttributes))
            {
                TriggerRemoteEvaluationAsync(newAttributes).ConfigureAwait(false);
            }

            Attributes = newAttributes;
            _previousAttributes = newAttributes?.DeepClone() as JObject;

            if (attributes != null)
            {
                Attributes = JObject.FromObject(attributes);
                _logger?.LogDebug("Updated attributes from object");
            }
            else
            {
                Attributes = new JObject();
                _logger?.LogDebug("Cleared attributes");
            }

            RefreshStickyBucketsForChangedAttributes();
        }

        /// <summary>
        /// Sets the user's remote saved groups, for example from your back end's resolver. They take precedence over a
        /// <c>__gb_remoteGroupIds</c> attribute; null clears them.
        /// </summary>
        /// <remarks>
        /// Leave them null rather than empty while the groups are unresolved: an empty list says the user belongs to
        /// none, which lets every "not in group" rule pass. With remote evaluation, the features are evaluated again.
        /// </remarks>
        /// <param name="remoteGroupIds">The IDs of the remote saved groups the user is in.</param>
        public Task SetRemoteGroupIds(IEnumerable<string> remoteGroupIds)
        {
            _remoteGroupIds = remoteGroupIds?.ToList();

            return _context.RemoteEval ? TriggerRemoteEvaluationAsync(Attributes) : Task.CompletedTask;
        }

        /// <summary>
        /// Merges additional attributes with existing ones.
        /// </summary>
        /// <param name="additionalAttributes">Additional attributes to merge</param>
        public void MergeAttributes(IDictionary<string, object> additionalAttributes)
        {
            if (additionalAttributes == null) return;
            var oldAttributes = Attributes?.DeepClone() as JObject;


            foreach (var kvp in additionalAttributes)
            {
                Attributes[kvp.Key] = JToken.FromObject(kvp.Value);
            }

            if (_context.RemoteEval && ShouldTriggerRemoteEvaluation(Attributes))
            {
                TriggerRemoteEvaluationAsync(Attributes).ConfigureAwait(false);
            }

            _previousAttributes = Attributes?.DeepClone() as JObject;

            _logger?.LogDebug("Merged {Count} additional attributes", additionalAttributes.Count);

            RefreshStickyBucketsForChangedAttributes();
        }

        /// <summary>
        /// Merges additional attributes from an anonymous object with existing ones.
        /// </summary>
        /// <param name="additionalAttributes">Additional attributes to merge as anonymous object</param>
        public void MergeAttributes(object additionalAttributes)
        {
            if (additionalAttributes == null) return;

            var oldAttributes = Attributes?.DeepClone() as JObject;

            var additionalJObject = JObject.FromObject(additionalAttributes);
            foreach (var property in additionalJObject.Properties())
            {
                Attributes[property.Name] = property.Value;
            }

            if (_context.RemoteEval && ShouldTriggerRemoteEvaluation(Attributes))
            {
                TriggerRemoteEvaluationAsync(Attributes).ConfigureAwait(false);
            }

            _previousAttributes = Attributes?.DeepClone() as JObject;

            _logger?.LogDebug("Merged additional attributes from object");

            RefreshStickyBucketsForChangedAttributes();
        }

        /// <inheritdoc />
        public bool IsOn(string key)
        {
            return EvalFeature(key).On;
        }

        /// <inheritdoc />
        public bool IsOff(string key)
        {
            return EvalFeature(key).Off;
        }

        /// <summary>
        /// Asynchronously checks whether the specified feature is enabled.
        /// </summary>
        /// <param name="key">The feature key.</param>
        /// <param name="cancellationToken">Optional cancellation token.</param>
        /// <returns><c>true</c> if the feature is on; otherwise, <c>false</c>.</returns>
        public async Task<bool> IsOnAsync(string key, CancellationToken? cancellationToken = null)
        {
            await EnsureFeaturesLoaded(cancellationToken).ConfigureAwait(false);
            var result = EvaluateFeature(key);
            var value = result.Value;
            return !value.IsNull() && value.ToObject<bool>();
        }

        /// <summary>
        /// Asynchronously checks whether the specified feature is disabled.
        /// </summary>
        /// <param name="key">The feature key.</param>
        /// <param name="cancellationToken">Optional cancellation token.</param>
        /// <returns><c>true</c> if the feature is off; otherwise, <c>false</c>.</returns>
        public async Task<bool> IsOffAsync(string key, CancellationToken? cancellationToken = null)
        {
            var on = await IsOnAsync(key, cancellationToken).ConfigureAwait(false);
            return !on;
        }

        /// <summary>
        /// Subscribes a synchronous callback to experiment/feature evaluations.
        /// </summary>
        public IDisposable Subscribe(Action<Experiment, ExperimentResult> callback)
        {
            if (callback == null) throw new ArgumentNullException(nameof(callback));
            _subscribers.Add(callback);
            return new Subscription(() => _subscribers.Remove(callback));
        }

        /// <summary>
        /// Subscribes an asynchronous callback to experiment/feature evaluations.
        /// </summary>
        public IDisposable SubscribeAsync(Func<Experiment, ExperimentResult, Task> callback)
        {
            if (callback == null) throw new ArgumentNullException(nameof(callback));
            _asyncSubscribers.Add(callback);
            return new Subscription(() => _asyncSubscribers.Remove(callback));
        }

        private class Subscription : IDisposable
        {
            private readonly Action _unsubscribe;
            private bool _disposed;

            public Subscription(Action unsubscribe)
            {
                _unsubscribe = unsubscribe;
            }

            public void Dispose()
            {
                if (!_disposed)
                {
                    _unsubscribe();
                    _disposed = true;
                }
            }
        }



        /// <inheritdoc />
        public T GetFeatureValue<T>(string key, T fallback, bool alwaysLoadFeatures = false)
        {
            // Prefer callers to use the async APIs.
            if (alwaysLoadFeatures)
            {
                LoadFeaturesWithoutCapturingContext();
            }

            var result = EvaluateFeature(key);

            return ConvertFeatureValue(key, result.Value, fallback);
        }

        /// <inheritdoc />
        public async Task<T> GetFeatureValueAsync<T>(string key, T fallback, CancellationToken? cancellationToken = null)
        {
            var result = await EvalFeatureAsync(key, cancellationToken).ConfigureAwait(false);

            return ConvertFeatureValue(key, result.Value, fallback);
        }
        
        /// <inheritdoc />
        private T ConvertFeatureValue<T>(string key, JToken value, T fallback)
        {
            if (value.IsNull())
            {
                return fallback;
            }

            try
            {
                return value.ToObject<T>();
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Feature '{FeatureId}' has a value of type '{ValueType}' that cannot be read as '{RequestedType}', returning the fallback instead", key, value.Type, typeof(T).Name);

                return fallback;
            }
        }

        /// <inheritdoc />
        public IDictionary<string, ExperimentAssignment> GetAllResults()
        {
            return _assigned;
        }

        /// <inheritdoc />
        public FeatureResult EvalFeature(string featureId, bool alwaysLoadFeatures = false)
        {
            if (alwaysLoadFeatures)
            {
                LoadFeaturesWithoutCapturingContext();
            }

            return EvaluateFeature(featureId);
        }

        /// <summary>
        /// Blocks on a load without leaving it anything to post back to this thread. ConfigureAwait only
        /// governs the SDK's own awaits; a feature repository supplied on the <see cref="Context"/> is the
        /// application's code, and under a single-threaded synchronization context its continuation would
        /// be queued to the thread this call is holding. Starting the load where there is no context to
        /// capture settles it for every participant rather than only for the SDK.
        /// </summary>
        private void LoadFeaturesWithoutCapturingContext()
        {
            if (SynchronizationContext.Current is null)
            {
                LoadFeatures().GetAwaiter().GetResult();

                return;
            }

            Task.Run(() => LoadFeatures()).GetAwaiter().GetResult();
        }

        public async Task<FeatureResult> EvalFeatureAsync(string featureId, CancellationToken? cancellationToken = null)
        {
            await EnsureFeaturesLoaded(cancellationToken).ConfigureAwait(false);

            return EvaluateFeature(featureId);
        }

        /// <summary>
        /// Loads the features these methods evaluate against, unless there is nowhere to load them from.
        /// A payload supplied on the <see cref="Context"/> - plaintext or encrypted - with no client key
        /// and no repository of the caller's own is a deliberately offline setup: fetching would call an
        /// API that was never configured, and a response that did arrive would replace the payload the
        /// caller supplied.
        /// </summary>
        private async Task EnsureFeaturesLoaded(CancellationToken? cancellationToken)
        {
            if (!_canFetchFeatures)
            {
                _logger.LogDebug("No client key and no supplied repository, evaluating the features the context carried");

                return;
            }

            await LoadFeaturesWithoutCapturingContextAsync(cancellationToken).ConfigureAwait(false);
        }

        private Task LoadFeaturesWithoutCapturingContextAsync(CancellationToken? cancellationToken)
        {
            if (SynchronizationContext.Current is null)
            {
                return LoadFeatures(cancellationToken: cancellationToken);
            }

            return Task.Run(() => LoadFeatures(cancellationToken: cancellationToken));
        }
        /// <summary>
        /// Evaluates a feature against this instance's current state.
        /// </summary>
        /// <remarks>
        /// The rules live in <see cref="FeatureEvaluationProvider"/>, which holds no state of its own and
        /// is given everything it needs through an <see cref="EvaluationContext"/>. Tracking and assignment
        /// stay here, reached through the callbacks on that context, so what is reported and how often it
        /// is reported has not moved.
        /// </remarks>
        private FeatureResult EvaluateFeature(string featureId)
        {
            return _featureEvaluator.EvaluateFeature(featureId, BuildEvaluationContext());
        }

        /// <inheritdoc />
        public ExperimentResult Run(Experiment experiment)
        {
            try
            {
                if (experiment != null && !experiment.DisableStickyBucketing)
                {
                    RefreshStickyBuckets(null, new[] { experiment });
                }

                ExperimentResult result = _experimentEvaluator.RunExperiment(experiment, null, BuildEvaluationContext());

                TryAssignExperimentResult(experiment, result);

                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Encountered an unhandled exception while executing '{nameof(Run)}'");

                return null;
            }
        }

        /// <inheritdoc />
        public async Task LoadFeatures(GrowthBookRetrievalOptions options = null, CancellationToken? cancellationToken = null)
        {
            var result = await LoadFeaturesWithResult(options, cancellationToken).ConfigureAwait(false);

            if (!result.Success)
            {
                // For backward compatibility, we still throw exceptions in the original LoadFeatures method
                // Users who want better error handling should use LoadFeaturesWithResult
                throw result.Exception ?? new GrowthBookException(result.ErrorMessage);
            }
        }

        /// <inheritdoc />
        public async Task<FeatureLoadResult> LoadFeaturesWithResult(GrowthBookRetrievalOptions options = null, CancellationToken? cancellationToken = null)
        {
            try
            {
                _logger.LogInformation("Loading features from the repository");
                IDictionary<string, Feature> features;
                var startedAtVersion = CurrentRefreshVersion();

                var isRemoteEvaluation = _canEvaluateRemotely && RemoteEvaluationUtilities.IsValidForRemoteEvaluation(_context);
                long sequence = 0;

                if (isRemoteEvaluation)
                {
                    sequence = Interlocked.Increment(ref _remoteEvaluationSequence);
                }

                // Use remote evaluation if enabled and configured
                if (_context.RemoteEval && RemoteEvaluationUtilities.IsValidForRemoteEvaluation(_context))
                {
                    var currentContext = CreateCurrentContext();
                    features = await _featureRepository.GetFeaturesWithContext(currentContext, options, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    features = await _featureRepository.GetFeatures(options, cancellationToken).ConfigureAwait(false);
                }

                if (features == null)
                {
                    var errorMessage = "Feature repository returned null - no features were loaded";
                    _logger.LogWarning(errorMessage);
                    return FeatureLoadResult.CreateFailure(errorMessage);
                }

                if (isRemoteEvaluation)
                {
                    if (!TryInstallRemoteEvaluation(features, sequence))
                    {
                        _logger.LogInformation("Loading features has completed, but a newer remote evaluation arrived while it was in flight and was kept");

                        return FeatureLoadResult.CreateSuccess(Features.Count);
                    }
                }
                else if (!TryInstallLoadedFeatures(features, startedAtVersion))
                {
                    _logger.LogInformation("Loading features has completed, but a newer refresh arrived while it was in flight and was kept");

                    await PendingRefreshesInstalled().ConfigureAwait(false);

                    return FeatureLoadResult.CreateSuccess(Features.Count);
                }

                RefreshStickyBuckets();
                var featureCount = Features.Count;

                _logger.LogInformation($"Loading features has completed, retrieved '{featureCount}' features");

                return FeatureLoadResult.CreateSuccess(featureCount);
            }
            catch (FeatureLoadException ex)
            {
                var errorMessage = $"Failed to load features: {ex.Message}";
                _logger.LogError(ex, errorMessage);

                // Keep Features as is (don't set to null) to avoid NullReferenceExceptions
                return FeatureLoadResult.CreateFailure(errorMessage, ex, ex.StatusCode);
            }
            catch (Exception ex)
            {
                var errorMessage = $"Encountered an unhandled exception while loading features: {ex.Message}";
                _logger.LogError(ex, errorMessage);

                // Keep Features as is (don't set to null) to avoid NullReferenceExceptions
                return FeatureLoadResult.CreateFailure(errorMessage, ex);
            }
        }

        private void TryAssignExperimentResult(Experiment experiment, ExperimentResult result)
        {
            var assignment = new ExperimentAssignment { Experiment = experiment, Result = result };
            bool shouldFireCallbacks = false;

            // Always record the assignment locally for GetAllResults()
            if (!_assigned.TryGetValue(experiment.Key, out ExperimentAssignment prev)
                || prev.Result.InExperiment != result.InExperiment
                || prev.Result.VariationId != result.VariationId)
            {
                _assigned[experiment.Key] = assignment;
                shouldFireCallbacks = true;
            }

            // Also use repository tracking if available (for preventing duplicate callbacks across instances)
            if (_featureRepository != null)
            {
                if (!_featureRepository.HasIdenticalAssignment(experiment.Key, assignment))
                {
                    _featureRepository.RecordAssignment(experiment.Key, assignment);
                }
            }

            // Fire subscription callbacks if needed
            if (shouldFireCallbacks)
            {
                NotifySubscribers(experiment, result);
            }
        }

        /// <summary>
        /// Calls the tracking callback function to track experiment assignment.
        /// </summary>
        /// <param name="experiment">The experiment that was assigned.</param>
        /// <param name="result">The result of the assignment.</param>
        /// <summary>
        /// Gathers everything an evaluation needs from this instance into one object.
        /// </summary>
        /// <remarks>
        /// Built per call, so every rule of one evaluation sees the same attributes even if the caller
        /// replaces them on another thread midway. Tracking and assignment are passed as callbacks
        /// rather than moved, so deduplication stays where it was - in <see cref="TryToTrack"/>, keyed
        /// the same way and shared through the feature repository exactly as before.
        /// </remarks>
        private EvaluationContext BuildEvaluationContext()
        {
            var global = new GlobalContext
            {
                Features = Features,
                SavedGroups = _savedGroups,
                Experiments = Experiments,
                Enabled = Enabled,
                QaMode = _qaMode,
                ForcedVariations = ForcedVariations,
                TrackingCallback = TryToTrack,
                OnExperimentAssigned = TryAssignExperimentResult,
                OnSubscriberNotification = NotifySubscribers,
                StickyBucketService = _stickyBucketService
            };

            var user = new UserContext
            {
                Attributes = Attributes,
                RemoteGroupIds = _remoteGroupIds,
                StickyBucketAssignmentDocs = _stickyBucketAssignmentDocs,
                Url = Url
            };

            if (Volatile.Read(ref _warnedMissingRemoteGroupIds) == 0
                && RemoteSavedGroups.IsMissingRemoteGroupIds(user.Attributes, user.RemoteGroupIds, _savedGroups)
                && Interlocked.Exchange(ref _warnedMissingRemoteGroupIds, 1) == 0)
            {
                _logger.LogWarning("The payload has remote saved groups, but the user has no remote group IDs. Rules using them won't match. See SetRemoteGroupIds.");
            }

            return new EvaluationContext(global, user);
        }

        private void TryToTrack(Experiment experiment, ExperimentResult result)
        {
            if (_trackingCallback == null)
            {
                return;
            }

            string key = result.HashAttribute + result.HashValue + experiment.Key + result.VariationId;

            // Use atomic operations to prevent race conditions in concurrent scenarios
            bool shouldTrack = false;

            if (_featureRepository != null)
            {
                // TryMarkAsTracked returns true only if key was successfully added (didn't exist before)
                shouldTrack = _featureRepository.TryMarkAsTracked(key);
            }
            else
            {
                // TryAdd returns true only if key was successfully added (didn't exist before)
                shouldTrack = _tracked.TryAdd(key, 0);
            }

            if (shouldTrack)
            {
                try
                {
                    _trackingCallback(experiment, result);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Encountered unhandled exception during tracking callback for experiment with combined key \'{Key}\'", key);
                }
            }
        }

         /// <summary>
        /// Validates that remote evaluation configuration is correct.
        /// </summary>
        /// <param name="context">The context to validate</param>
        private static void ValidateRemoteEvaluationConfiguration(Context context)
        {
            if (!context.RemoteEval) return;

            if (string.IsNullOrWhiteSpace(context.ClientKey))
            {
                throw new ArgumentException("ClientKey is required when RemoteEval is enabled", nameof(context));
            }

            if (string.IsNullOrWhiteSpace(context.ApiHost))
            {
                throw new ArgumentException("ApiHost is required when RemoteEval is enabled", nameof(context));
            }

            if (!string.IsNullOrWhiteSpace(context.DecryptionKey))
            {
                throw new ArgumentException("RemoteEval cannot be used with DecryptionKey - features are evaluated server-side", nameof(context));
            }
        }

        /// <summary>
        /// Determines if remote evaluation should be triggered based on attribute or forced variation changes.
        /// </summary>
        /// <param name="newAttributes">The new attributes to check</param>
        /// <returns>True if remote evaluation should be triggered</returns>
        private bool ShouldTriggerRemoteEvaluation(JObject newAttributes)
        {
            // Check if attributes changed
            var attributesChanged = RemoteEvaluationUtilities.ShouldTriggerRemoteEvaluation(
                _previousAttributes,
                newAttributes,
                _context.CacheKeyAttributes
            );

            // Check if forced variations changed
            var forcedVariationsChanged = RemoteEvaluationUtilities.ShouldTriggerRemoteEvaluationForForcedVariations(
                _previousForcedVariations,
                ForcedVariations
            );

            return attributesChanged || forcedVariationsChanged;
        }

        /// <summary>
        /// Triggers remote evaluation asynchronously when attribute changes are detected.
        /// </summary>
        /// <param name="newAttributes">The new attributes</param>
        private async Task TriggerRemoteEvaluationAsync(JObject newAttributes)
        {
            try
            {
                _logger?.LogDebug("Triggering remote evaluation due to attribute changes");

                var sequence = Interlocked.Increment(ref _remoteEvaluationSequence);
                var startedAtVersion = CurrentRefreshVersion();
                var currentContext = CreateCurrentContext();
                var features = await _featureRepository.GetFeaturesWithContext(currentContext).ConfigureAwait(false);

                if (features is null)
                {
                    return;
                }

                if (!_canEvaluateRemotely)
                {
                    if (TryInstallLoadedFeatures(features, startedAtVersion))
                    {
                        RefreshStickyBuckets();
                        _logger?.LogDebug("Adopted {Count} features from a cache read made in place of a remote evaluation", features.Count);
                    }

                    return;
                }

                if (TryInstallRemoteEvaluation(features, sequence))
                {
                    RefreshStickyBuckets();
                    _logger?.LogDebug("Remote evaluation completed, updated {Count} features", features.Count);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to trigger remote evaluation, continuing with cached features");
            }
        }

        /// <summary>
        /// Creates a context object with current state for remote evaluation.
        /// </summary>
        /// <returns>A context object with current state</returns>
        private Context CreateCurrentContext()
        {
            return new Context
            {
                RemoteEval = _context.RemoteEval,
                ApiHost = _context.ApiHost,
                ClientKey = _context.ClientKey,
                CacheKeyAttributes = _context.CacheKeyAttributes,
                Attributes = Attributes,
                RemoteGroupIds = _remoteGroupIds,
                ForcedVariations = ForcedVariations,
                Url = Url
            };
        }


        /// <summary>
        /// Notifies all synchronous and asynchronous subscribers about a feature or experiment evaluation result.
        /// </summary>
        /// <param name="experiment">The experiment that was evaluated (null if feature evaluation).</param>
        /// <param name="result">The result of the evaluation.</param>
        private void NotifySubscribers(Experiment experiment, ExperimentResult result)
        {
            foreach (var subscriber in _subscribers)
            {
                try
                {
                    subscriber(experiment, result);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Encountered unhandled exception in synchronous subscriber.");
                }
            }

            foreach (var asyncSubscriber in _asyncSubscribers)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await asyncSubscriber(experiment, result).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Encountered unhandled exception in asynchronous subscriber.");
                    }
                });
            }
        }
    }
}
