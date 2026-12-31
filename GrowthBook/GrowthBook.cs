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
    public class GrowthBook : IGrowthBookState, IDisposable
    {
        private readonly bool _qaMode;
        private readonly object _destroyCallbackLock = new object();
        private List<DestroyRegistration> _destroyCallbacks = new List<DestroyRegistration>();
        private readonly ConcurrentDictionary<string, ExperimentAssignment> _assigned;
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
        private readonly bool _ownsFeatureRepository;
        private readonly Context _context;

        /// <summary>
        /// Whether there is anywhere to fetch features from at all.
        /// </summary>
        private readonly bool _canFetchFeatures;
        private JObject _previousAttributes;
        private readonly object _attributesLock = new object();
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
            _assigned = new ConcurrentDictionary<string, ExperimentAssignment>();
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
                _ownsFeatureRepository = false;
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
            if (!disposing)
            {
                return;
            }

            lock (_destroyCallbackLock)
            {
                if (_disposedValue)
                {
                    return;
                }

                _disposedValue = true;
            }

            FireDestroyCallbacks();

            Attributes = null;
            ForcedVariations = null;
            _trackingCallback = null;

            try
            {
                Features?.Clear();
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Encountered unhandled exception while clearing the loaded features");
            }

            _assigned.Clear();
            _tracked.Clear();
            _subscribers.Clear();
            _asyncSubscribers.Clear();

            try
            {
                if (_ownsFeatureRepository)
                {
                    _featureRepository.Cancel();
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Encountered unhandled exception while cancelling the feature repository");
            }
            finally
            {
                if (_ownsLoggerFactory && _loggerFactory is IDisposable disposableFactory)
                {
                    disposableFactory.Dispose();
                }
            }
        }

        /// <inheritdoc />
        public bool IsDestroyed => Volatile.Read(ref _disposedValue);

        /// <inheritdoc />
        public IDisposable OnDestroy(Action callback)
        {
            if (callback is null)
            {
                return new Subscription(() => { });
            }

            lock (_destroyCallbackLock)
            {
                if (_disposedValue)
                {
                    _logger?.LogDebug("A destroy callback was registered after teardown and will not run");

                    return new Subscription(() => { });
                }

                var registration = new DestroyRegistration(callback);

                _destroyCallbacks.Add(registration);

                return new Subscription(() =>
                {
                    lock (_destroyCallbackLock)
                    {
                        registration.Callback = null;
                        _destroyCallbacks.Remove(registration);
                    }
                });
            }
        }

        /// <summary>
        /// Runs the registered destroy callbacks and releases them.
        /// </summary>
        private void FireDestroyCallbacks()
        {
            List<DestroyRegistration> callbacks;

            lock (_destroyCallbackLock)
            {
                callbacks = _destroyCallbacks;
                _destroyCallbacks = new List<DestroyRegistration>();
            }

            foreach (var registration in callbacks)
            {
                Action callback;

                lock (_destroyCallbackLock)
                {
                    callback = registration.Callback;
                    registration.Callback = null;
                }

                if (callback is null)
                {
                    continue;
                }

                try
                {
                    callback();
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Encountered unhandled exception in a destroy callback");
                }
            }
        }

        /// <summary>
        /// One registered callback. Cleared once it is unregistered or has run, so a handle the caller keeps does not
        /// keep what the callback captured alive. Read and written under <see cref="_destroyCallbackLock"/>.
        /// </summary>
        private sealed class DestroyRegistration
        {
            public DestroyRegistration(Action callback) => Callback = callback;

            public Action Callback { get; set; }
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

            ChangeAttributes(_ => newAttributes);

            if (attributes != null)
            {
                _logger?.LogDebug("Updated attributes with {Count} properties", attributes.Count);
            }
            else
            {
                _logger?.LogDebug("Cleared attributes");
            }

            RefreshStickyBuckets();
        }

        /// <summary>
        /// Updates user attributes from an anonymous object for singleton usage pattern.
        /// </summary>
        /// <param name="attributes">New user attributes as anonymous object</param>
        public void UpdateAttributes(object attributes)
        {
            var newAttributes = attributes != null ? JObject.FromObject(attributes) : new JObject();

            ChangeAttributes(_ => newAttributes);

            if (attributes != null)
            {
                _logger?.LogDebug("Updated attributes from object");
            }
            else
            {
                _logger?.LogDebug("Cleared attributes");
            }

            RefreshStickyBuckets();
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

            var additions = new JObject();

            foreach (var kvp in additionalAttributes)
            {
                additions[kvp.Key] = kvp.Value is null ? JValue.CreateNull() : JToken.FromObject(kvp.Value);
            }

            MergeAttributes(additions);

            _logger?.LogDebug("Merged {Count} additional attributes", additionalAttributes.Count);

            RefreshStickyBuckets();
        }

        /// <summary>
        /// Merges additional attributes from an anonymous object with existing ones.
        /// </summary>
        /// <param name="additionalAttributes">Additional attributes to merge as anonymous object</param>
        public void MergeAttributes(object additionalAttributes)
        {
            if (additionalAttributes == null) return;

            MergeAttributes(JObject.FromObject(additionalAttributes));

            _logger?.LogDebug("Merged additional attributes from object");

            RefreshStickyBuckets();
        }

        /// <summary>
        /// Merges into a copy and publishes it in one assignment, as the JavaScript SDK's <c>updateAttributes</c> does.
        /// Written in place, the object an evaluation in flight was reading changed under it, and so did the caller's
        /// own <see cref="Context.Attributes"/>.
        /// </summary>
        private void MergeAttributes(JObject additions)
        {
            ChangeAttributes(current =>
            {
                var merged = current?.DeepClone() as JObject ?? new JObject();

                foreach (var property in additions.Properties())
                {
                    merged[property.Name] = property.Value;
                }

                return merged;
            });
        }

        /// <summary>
        /// Removes an attribute from a copy and publishes it, the way a merge is published.
        /// </summary>
        internal void RemoveAttribute(string key)
        {
            ChangeAttributes(current =>
            {
                var changed = current?.DeepClone() as JObject ?? new JObject();
                changed.Remove(key);

                return changed;
            });

            RefreshStickyBuckets();
        }

        /// <summary>
        /// Publishes changed attributes and decides on a remote evaluation in one step, so overlapping changes are each
        /// compared with the one published before them. The request starts afterwards and posts the latest attributes.
        /// </summary>
        private void ChangeAttributes(Func<JObject, JObject> change)
        {
            JObject changed;
            bool evaluate;

            lock (_attributesLock)
            {
                changed = change(Attributes);
                evaluate = _context.RemoteEval && ShouldTriggerRemoteEvaluation(changed);

                Attributes = changed;
                _previousAttributes = changed.DeepClone() as JObject;
            }

            if (evaluate)
            {
                TriggerRemoteEvaluationAsync(changed).ConfigureAwait(false);
            }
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
            return new Dictionary<string, ExperimentAssignment>(_assigned);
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

        /// <summary>
        /// Refreshes the feature definitions from the API. With <paramref name="force"/> set the request is
        /// made regardless of how fresh the cache is, and any configured refresh interval is ignored;
        /// evaluation keeps using the cached values until the new ones arrive. Without it, a refresh asked for
        /// while attempts are held off after a failed fetch is reported as a failure, and no request is made.
        /// </summary>
        /// <param name="force">Whether to bypass the cache freshness check.</param>
        /// <param name="cancellationToken">The cancellation token for this operation.</param>
        /// <returns>A <see cref="FeatureLoadResult"/> describing the outcome.</returns>
        public Task<FeatureLoadResult> RefreshFeatures(bool force = true, CancellationToken? cancellationToken = null)
        {
            var options = new GrowthBookRetrievalOptions
            {
                ForceRefresh = force,
                WaitForCompletion = true
            };

            return LoadFeaturesWithResult(options, cancellationToken);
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
            if (experiment.Key == null)
            {
                _logger?.LogDebug("Experiment has no key, so its result is not recorded for GetAllResults");
                NotifySubscribers(experiment, result);

                return;
            }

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

            string key = ExperimentEvaluationProvider.GetTrackingKey(experiment, result);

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

                var currentContext = CreateCurrentContext();
                var features = await _featureRepository.GetFeaturesWithContext(currentContext).ConfigureAwait(false);

                if (features != null)
                {
                    Features = features;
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
