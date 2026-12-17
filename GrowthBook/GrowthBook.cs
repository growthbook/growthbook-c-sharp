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
        private readonly IStickyBucketService _stickyBucketService;
        private readonly IDictionary<string, StickyAssignmentsDocument> _stickyBucketAssignmentDocs;
        private readonly ILogger<GrowthBook> _logger;
        private readonly JObject _savedGroups;
        private readonly ILoggerFactory _loggerFactory;
        private readonly bool _ownsLoggerFactory;
        private readonly Context _context;

        /// <summary>
        /// Whether there is anywhere to fetch features from at all.
        /// </summary>
        private readonly bool _canFetchFeatures;
        private JObject _previousAttributes;
        private readonly object _remoteEvaluationLock = new object();
        private long _remoteEvaluationsStarted;
        private long _installedRemoteEvaluation;
        private long _installedStateVersion;
        private long _publishedStateVersion = -1;
        private IDictionary<string, Feature> _unpublishedFeatures;
        private long _remoteEvaluationStateVersion;
        private TaskCompletionSource<RemoteEvaluationOutcome> _stateChangeEvaluation;
        private TaskCompletionSource<bool> _installedStickyBuckets;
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
                var featureCache = new InMemoryFeatureCache(cacheExpirationInSeconds: 60);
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

        /// <summary>
        /// Loads the sticky bucket assignments after the attributes changed, for the features published and for those of
        /// a remote answer still loading its sticky buckets before it is published, possibly for the previous attributes.
        /// </summary>
        private void RefreshStickyBucketsForChangedAttributes()
        {
            IDictionary<string, Feature> unpublished;

            lock (_remoteEvaluationLock)
            {
                unpublished = _unpublishedFeatures;
            }

            RefreshStickyBuckets();

            if (unpublished != null)
            {
                RefreshStickyBuckets(unpublished, Experiments);
            }
        }

        private void RefreshStickyBuckets(IDictionary<string, Feature> features, IList<Experiment> experiments)
        {
            if (_stickyBucketService is null)
            {
                return;
            }

            var identifiers = ExperimentUtilities.DeriveIdentifierAttributes(features, experiments, Attributes ?? new JObject()).ToList();

            if (identifiers.Count == 0)
            {
                return;
            }

            IDictionary<string, StickyAssignmentsDocument> stored;

            try
            {
                stored = _stickyBucketService.GetAllAssignments(identifiers);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not load sticky bucket assignments, keeping the ones already held");

                return;
            }

            if (stored is null)
            {
                return;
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
                    Attributes = null;
                    Features.Clear();
                    ForcedVariations = null;
                    _trackingCallback = null;
                    _assigned.Clear();
                    _tracked.Clear();
                    _subscribers.Clear();
                    _asyncSubscribers.Clear();
                    _featureRepository.Cancel();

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

            ApplyAttributeChange(() =>
            {
                var reevaluate = _context.RemoteEval && ShouldTriggerRemoteEvaluation(newAttributes);

                Attributes = newAttributes;

                return reevaluate;
            });

            if (attributes != null)
            {
                _logger?.LogDebug("Updated attributes with {Count} properties", attributes.Count);
            }
            else
            {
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

            ApplyAttributeChange(() =>
            {
                var reevaluate = _context.RemoteEval && ShouldTriggerRemoteEvaluation(newAttributes);

                Attributes = newAttributes;

                return reevaluate;
            });

            if (attributes != null)
            {
                _logger?.LogDebug("Updated attributes from object");
            }
            else
            {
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
            RemoteEvaluation evaluation = null;

            lock (_remoteEvaluationLock)
            {
                _remoteGroupIds = remoteGroupIds?.ToList();

                if (_context.RemoteEval)
                {
                    evaluation = BeginStateChangeEvaluation();
                }
            }

            return evaluation is null ? Task.CompletedTask : TriggerRemoteEvaluationAsync(evaluation);
        }

        /// <summary>
        /// Merges additional attributes with existing ones.
        /// </summary>
        /// <param name="additionalAttributes">Additional attributes to merge</param>
        public void MergeAttributes(IDictionary<string, object> additionalAttributes)
        {
            if (additionalAttributes == null) return;
            var oldAttributes = Attributes?.DeepClone() as JObject;


            ApplyAttributeChange(() =>
            {
                foreach (var kvp in additionalAttributes)
                {
                    Attributes[kvp.Key] = JToken.FromObject(kvp.Value);
                }

                return _context.RemoteEval && ShouldTriggerRemoteEvaluation(Attributes);
            });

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

            ApplyAttributeChange(() =>
            {
                foreach (var property in additionalJObject.Properties())
                {
                    Attributes[property.Name] = property.Value;
                }

                return _context.RemoteEval && ShouldTriggerRemoteEvaluation(Attributes);
            });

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

                // Use remote evaluation if enabled and configured
                if (_context.RemoteEval && RemoteEvaluationUtilities.IsValidForRemoteEvaluation(_context))
                {
                    var outcome = await EvaluateRemotelyAsync(NumberRemoteEvaluation(), options, cancellationToken).ConfigureAwait(false);

                    while (outcome == RemoteEvaluationOutcome.Superseded)
                    {
                        outcome = await WaitForStateChangeEvaluationAsync(cancellationToken).ConfigureAwait(false);
                    }

                    if (outcome == RemoteEvaluationOutcome.NoFeatures)
                    {
                        var noFeaturesMessage = "Feature repository returned null - no features were loaded";
                        _logger.LogWarning(noFeaturesMessage);
                        return FeatureLoadResult.CreateFailure(noFeaturesMessage);
                    }

                    // Installed by the evaluation itself, under its lock; assigning here could undo a newer one.
                    var remoteFeatureCount = Features.Count;
                    _logger.LogInformation("Remote evaluation has completed, retrieved '{FeatureCount}' features", remoteFeatureCount);

                    return FeatureLoadResult.CreateSuccess(remoteFeatureCount);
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

                Features = features;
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
        /// Changes the attributes, records them as the ones last evaluated for, and numbers the remote evaluation the
        /// change calls for, all under the lock remote evaluations are numbered under. Done in separate steps, a second
        /// change could compare against attributes the first had not recorded yet, decide nothing had changed, and leave
        /// the instance with its attributes and the first change's features. The request is made once the lock is
        /// released, from the copy taken under it.
        /// </summary>
        /// <param name="change">Changes the attributes and says whether remote evaluation has to run again.</param>
        private void ApplyAttributeChange(Func<bool> change)
        {
            RemoteEvaluation evaluation = null;

            lock (_remoteEvaluationLock)
            {
                var reevaluate = change();

                _previousAttributes = Attributes?.DeepClone() as JObject;

                if (reevaluate)
                {
                    evaluation = BeginStateChangeEvaluation();
                }
            }

            if (evaluation != null)
            {
                _ = TriggerRemoteEvaluationAsync(evaluation);
            }
        }

        /// <summary>
        /// Runs the remote evaluation a change of attributes or remote group IDs called for, and tells the loads it
        /// overtook how it ended.
        /// </summary>
        private async Task TriggerRemoteEvaluationAsync(RemoteEvaluation evaluation)
        {
            try
            {
                _logger?.LogDebug("Triggering remote evaluation due to attribute changes");

                var outcome = await EvaluateRemotelyAsync(evaluation, null, null).ConfigureAwait(false);

                evaluation.Completion.TrySetResult(outcome);

                if (outcome == RemoteEvaluationOutcome.Installed)
                {
                    _logger?.LogDebug("Remote evaluation completed, updated {Count} features", Features.Count);
                }
                else if (outcome == RemoteEvaluationOutcome.NoFeatures)
                {
                    await WaitForCurrentStateStickyBucketsAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                evaluation.Completion.TrySetException(ex);

                // Marks the failure observed: no load may ever wait for it.
                _ = evaluation.Completion.Task.Exception;

                _logger?.LogWarning(ex, "Failed to trigger remote evaluation, continuing with cached features");

                await WaitForCurrentStateStickyBucketsAsync().ConfigureAwait(false);
            }
        }

        private async Task WaitForCurrentStateStickyBucketsAsync()
        {
            if (TryGetCurrentStateStickyBuckets(out var stickyBuckets))
            {
                await WaitForStickyBucketsAsync(stickyBuckets, null).ConfigureAwait(false);
            }
        }

        private enum RemoteEvaluationOutcome
        {
            Installed,
            NoFeatures,
            Superseded
        }

        /// <summary>
        /// A remote evaluation's number, the version of the state it was asked for with, and a copy of that state.
        /// </summary>
        private sealed class RemoteEvaluation
        {
            public RemoteEvaluation(long number, long stateVersion, Context request, TaskCompletionSource<RemoteEvaluationOutcome> completion)
            {
                Number = number;
                StateVersion = stateVersion;
                Request = request;
                Completion = completion;
            }

            public long Number { get; }

            public long StateVersion { get; }

            public Context Request { get; }

            /// <summary>
            /// Set for an evaluation a change of state started, and finished when it ends or the next change starts.
            /// </summary>
            public TaskCompletionSource<RemoteEvaluationOutcome> Completion { get; }
        }

        /// <summary>
        /// Numbers a remote evaluation and copies the state it is asked for with, under the lock that state is changed
        /// under, so the request carries the state its version says it does.
        /// </summary>
        private RemoteEvaluation NumberRemoteEvaluation(TaskCompletionSource<RemoteEvaluationOutcome> completion = null)
        {
            lock (_remoteEvaluationLock)
            {
                return new RemoteEvaluation(++_remoteEvaluationsStarted, _remoteEvaluationStateVersion, CreateCurrentContext(), completion);
            }
        }

        /// <summary>
        /// Records that the state remote evaluations are asked for with has changed, and numbers the evaluation the change
        /// calls for. The previous change's evaluation is superseded from now on, so the loads waiting for it move on to
        /// this one instead of waiting for a request whose answer can no longer be installed. Called under the lock the
        /// change is made under.
        /// </summary>
        private RemoteEvaluation BeginStateChangeEvaluation()
        {
            _remoteEvaluationStateVersion++;

            var replaced = _stateChangeEvaluation;
            _stateChangeEvaluation = new TaskCompletionSource<RemoteEvaluationOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            replaced?.TrySetResult(RemoteEvaluationOutcome.Superseded);

            return NumberRemoteEvaluation(_stateChangeEvaluation);
        }

        /// <summary>
        /// Evaluates remotely, and installs the answer if the state it was asked for with is still current and no answer
        /// to a later request is installed already. Its features are published only once their sticky buckets are loaded,
        /// as the JavaScript SDK does, so no evaluation runs them without the user's stored assignments, and never if the
        /// state changed meanwhile.
        /// </summary>
        /// <remarks>
        /// An answer asked for before the attributes or remote group IDs changed is for state the instance no longer has,
        /// whichever arrives first, and is superseded; so is such a request that fails, unless its caller cancelled it.
        /// Requests for the same state do not supersede one another: an answer arriving after a later one's is left out,
        /// and the features its caller asked for are loaded all the same, once the latest answer's sticky buckets are.
        /// The latest answer installed also ends, once its sticky buckets are loaded, the wait of the loads the latest
        /// change overtook, whatever that change's own request still does.
        /// </remarks>
        private async Task<RemoteEvaluationOutcome> EvaluateRemotelyAsync(RemoteEvaluation evaluation, GrowthBookRetrievalOptions options, CancellationToken? cancellationToken)
        {
            IDictionary<string, Feature> features;
            bool installed;
            TaskCompletionSource<RemoteEvaluationOutcome> stateChange = null;
            Task installedStickyBuckets;

            try
            {
                features = await _featureRepository.GetFeaturesWithContext(evaluation.Request, options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!(cancellationToken?.IsCancellationRequested ?? false)
                && Interlocked.Read(ref _remoteEvaluationStateVersion) != evaluation.StateVersion)
            {
                return RemoteEvaluationOutcome.Superseded;
            }

            lock (_remoteEvaluationLock)
            {
                if (evaluation.StateVersion != _remoteEvaluationStateVersion)
                {
                    return RemoteEvaluationOutcome.Superseded;
                }

                if (features is null)
                {
                    return RemoteEvaluationOutcome.NoFeatures;
                }

                installed = evaluation.Number > _installedRemoteEvaluation;

                if (installed)
                {
                    _installedRemoteEvaluation = evaluation.Number;
                    _installedStateVersion = evaluation.StateVersion;
                    _unpublishedFeatures = features;
                    stateChange = _stateChangeEvaluation;

                    if (_installedStickyBuckets?.Task.IsCompleted != false)
                    {
                        _installedStickyBuckets = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                }

                installedStickyBuckets = _installedStickyBuckets?.Task;
            }

            if (installed)
            {
                try
                {
                    RefreshStickyBuckets(features, Experiments);
                }
                finally
                {
                    if (FinishStickyBucketsOfLatestInstall(evaluation, features))
                    {
                        stateChange?.TrySetResult(RemoteEvaluationOutcome.Installed);
                    }
                }
            }

            await WaitForStickyBucketsAsync(installedStickyBuckets, cancellationToken).ConfigureAwait(false);

            return IsPublishedFor(evaluation.StateVersion) ? RemoteEvaluationOutcome.Installed : RemoteEvaluationOutcome.Superseded;
        }

        /// <summary>
        /// Waits for the evaluation the latest change of state started, without holding up a caller that cancels, and
        /// reports how it ended. One overtaken in turn reports itself superseded, and the caller waits again. One that
        /// fails or brings no features does not fail the caller when another request already installed features for
        /// the current state.
        /// </summary>
        private async Task<RemoteEvaluationOutcome> WaitForStateChangeEvaluationAsync(CancellationToken? cancellationToken)
        {
            Task<RemoteEvaluationOutcome> evaluation;
            long stateVersion;

            lock (_remoteEvaluationLock)
            {
                evaluation = _stateChangeEvaluation?.Task ?? Task.FromResult(RemoteEvaluationOutcome.Installed);
                stateVersion = _remoteEvaluationStateVersion;
            }

            await WaitAsync(evaluation, cancellationToken).ConfigureAwait(false);

            Task stickyBuckets = null;

            try
            {
                var outcome = await evaluation.ConfigureAwait(false);

                if (outcome == RemoteEvaluationOutcome.Superseded
                    || (outcome == RemoteEvaluationOutcome.NoFeatures && !TryGetCurrentStateStickyBuckets(out stickyBuckets)))
                {
                    return outcome;
                }
            }
            catch (Exception) when (TryGetCurrentStateStickyBuckets(out stickyBuckets))
            {
            }

            await WaitForStickyBucketsAsync(stickyBuckets ?? Task.CompletedTask, cancellationToken).ConfigureAwait(false);

            return IsPublishedFor(stateVersion) ? RemoteEvaluationOutcome.Installed : RemoteEvaluationOutcome.Superseded;
        }

        /// <summary>
        /// Whether the features published are for the state of the given version or a later one. Features installed for
        /// a state that changed while their sticky buckets loaded never are.
        /// </summary>
        private bool IsPublishedFor(long stateVersion)
        {
            lock (_remoteEvaluationLock)
            {
                return _publishedStateVersion >= stateVersion;
            }
        }

        /// <summary>
        /// Waits for the loading of the installed features' sticky buckets, and then for that of an answer installed
        /// since while it is still going, so no install's loading is still going when it last looks.
        /// </summary>
        internal async Task WaitForStickyBucketsAsync(Task stickyBuckets, CancellationToken? cancellationToken)
        {
            while (stickyBuckets != null)
            {
                if (!stickyBuckets.IsCompleted)
                {
                    await WaitAsync(stickyBuckets, cancellationToken).ConfigureAwait(false);
                }

                lock (_remoteEvaluationLock)
                {
                    var latest = _installedStickyBuckets?.Task;

                    stickyBuckets = latest?.IsCompleted == false ? latest : null;
                }
            }
        }

        /// <summary>
        /// Publishes the installed features and completes the loading of their sticky buckets if the evaluation is still
        /// the latest one installed, and returns whether it was. Installs overlapping one another share that loading, so
        /// it ends with the latest one's. Features whose state changed during the loading are stale: their sticky buckets
        /// were loaded for the previous attributes, so they are not published.
        /// </summary>
        private bool FinishStickyBucketsOfLatestInstall(RemoteEvaluation evaluation, IDictionary<string, Feature> features)
        {
            lock (_remoteEvaluationLock)
            {
                if (evaluation.Number != _installedRemoteEvaluation)
                {
                    return false;
                }

                _unpublishedFeatures = null;

                // A change of state since has superseded the change this one would have ended.
                if (evaluation.StateVersion == _remoteEvaluationStateVersion)
                {
                    Features = features;
                    _publishedStateVersion = evaluation.StateVersion;
                }

                _installedStickyBuckets.TrySetResult(true);

                return true;
            }
        }

        /// <summary>
        /// Whether features for the current state are installed, published or still loading their sticky buckets before
        /// they are, and if so, the loading of their sticky buckets.
        /// </summary>
        private bool TryGetCurrentStateStickyBuckets(out Task stickyBuckets)
        {
            lock (_remoteEvaluationLock)
            {
                stickyBuckets = _installedStickyBuckets?.Task ?? Task.CompletedTask;

                return _installedStateVersion == _remoteEvaluationStateVersion;
            }
        }

        /// <summary>
        /// Waits for the task to complete, without holding up a caller that cancels, and without observing its outcome.
        /// </summary>
        private static async Task WaitAsync(Task task, CancellationToken? cancellationToken)
        {
            var token = cancellationToken ?? CancellationToken.None;

            if (!token.CanBeCanceled)
            {
                await Task.WhenAny(task).ConfigureAwait(false);

                return;
            }

            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            using (token.Register(() => cancelled.TrySetResult(true)))
            {
                await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
        }

        /// <summary>
        /// Creates a context object with current state for remote evaluation. The attributes are copied: the request is
        /// made after the lock is released, and they can be merged into meanwhile.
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
                Attributes = Attributes?.DeepClone() as JObject,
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
