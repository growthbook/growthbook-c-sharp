using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GrowthBook.Plugin
{
    /// <summary>
    /// An <see cref="IGrowthBookPlugin"/> that batches experiment and feature evaluation events
    /// and posts them to the GrowthBook ingestor endpoint.
    /// <para>
    /// Events are flushed either when the batch reaches <see cref="TrackingPluginConfig.BatchSize"/>
    /// or when <see cref="TrackingPluginConfig.BatchTimeout"/> elapses, whichever comes first.
    /// </para>
    /// <para>
    /// It works the way a JavaScript SDK plugin does, which each instance runs for itself. Every
    /// <see cref="GrowthBook"/> instance it is given to works with a queue and a deduplication cache of its own,
    /// and disposing the instance hands what is left over to be sent without waiting for it. So one plugin can be
    /// given to any number of instances, a singleton in dependency injection included. They share its
    /// configuration and HTTP client: <see cref="TrackingPluginConfig.HttpClient"/>, or one client for the whole
    /// process.
    /// </para>
    /// <para>
    /// <see cref="Close"/> flushes what the plugin itself holds and waits, up to
    /// <see cref="TrackingPluginConfig.CloseTimeout"/>, for the batches its instances have handed over that are
    /// still on their way, every time it is called. Events an instance still buffers are handed over when it is
    /// disposed or when <see cref="TrackingPluginConfig.BatchTimeout"/> elapses, so dispose the instances before
    /// closing the plugin at shutdown. A closed plugin starts sending again when it is initialised again.
    /// </para>
    /// <para>
    /// The plugin is disabled (no HTTP calls are made) when <see cref="TrackingPluginConfig.ClientKey"/>
    /// is null or empty.
    /// </para>
    /// </summary>
    public sealed class GrowthBookTrackingPlugin : IGrowthBookPlugin, IExperimentViewedPlugin, IFeatureEvaluatedPlugin, IPerInstancePlugin
    {
        /// <summary>
        /// The client a plugin given none sends through, one for the process as the JavaScript SDK has one fetch. A
        /// client per plugin would leave a connection pool behind for every plugin created per request.
        /// </summary>
        private static readonly Lazy<HttpClient> SharedClient = new Lazy<HttpClient>(() => new HttpClient());

        private readonly TrackingPluginConfig _config;

        /// <summary>
        /// The plugin this one was created from for an instance; null for one constructed directly.
        /// </summary>
        private readonly GrowthBookTrackingPlugin _source;
        private readonly HttpClient _httpClient;
        private readonly bool _disabled;
        private readonly ILogger _logger;

        private readonly object _lock = new object();
        private readonly List<TrackingEvent> _buffer = new List<TrackingEvent>();

        /// <summary>
        /// The events sent recently, and the order they were last seen in, for deduplication.
        /// </summary>
        private readonly Dictionary<string, (LinkedListNode<string> Node, long Occurrence)> _recentEvents = new Dictionary<string, (LinkedListNode<string> Node, long Occurrence)>();
        private readonly LinkedList<string> _recentEventOrder = new LinkedList<string>();
        private long _occurrences;

        private Timer _timer;
        private bool _closed;
        private int _disabledReported;

        /// <summary>
        /// The sends of the instances' plugins created from this one that have not finished, which closing this one
        /// waits for.
        /// </summary>
        private readonly HashSet<Task> _instanceSends = new HashSet<Task>();

        /// <summary>
        /// The batches handed over for sending, one after another.
        /// </summary>
        /// <remarks>
        /// A chain rather than a task per batch. Each flush blocks nothing and waits for the one before
        /// it, so a slow ingestor costs one pending send instead of a new worker for every batch; and
        /// <see cref="Close"/> has a single thing to wait on.
        /// </remarks>
        private Task _flushChain = Task.CompletedTask;
        private int _pendingBatches;

        public GrowthBookTrackingPlugin(TrackingPluginConfig config, ILogger logger = null)
        {
            _config = config;
            _logger = logger;
            _disabled = string.IsNullOrEmpty(config.ClientKey);
            _httpClient = config.HttpClient ?? SharedClient.Value;
        }

        private GrowthBookTrackingPlugin(GrowthBookTrackingPlugin source)
        {
            _config = source._config;
            _logger = source._logger;
            _disabled = source._disabled;
            _httpClient = source._httpClient;
            _source = source;
        }

        IGrowthBookPlugin IPerInstancePlugin.CreateForInstance() => new GrowthBookTrackingPlugin(_source ?? this);

        public void Init()
        {
            if (_disabled)
            {
                if (Interlocked.Exchange(ref (_source ?? this)._disabledReported, 1) == 0)
                {
                    _logger?.LogWarning("GrowthBookTrackingPlugin is disabled");
                }

                return;
            }

            lock (_lock)
            {
                if (!_closed)
                {
                    return;
                }

                _recentEvents.Clear();
                _recentEventOrder.Clear();

                _closed = false;
            }
        }

        public void OnExperimentViewed(Experiment experiment, ExperimentResult result, JObject attributes)
        {
            if (_disabled) return;

            Enqueue(TrackingEvent.ForExperiment(experiment, result, attributes));
        }

        public void OnFeatureEvaluated(string featureKey, FeatureResult result, JObject attributes)
        {
            if (_disabled) return;

            Enqueue(TrackingEvent.ForFeature(featureKey, result, attributes));
        }

        public void Close()
        {
            Task pending;
            Task[] instanceSends;

            lock (_lock)
            {
                if (!_closed)
                {
                    _closed = true;

                    _timer?.Dispose();
                    _timer = null;

                    var toFlush = DrainBuffer();

                    // The last batch joins the chain instead of being sent from here. Sent from here it would
                    // start on the caller's thread, and a caller blocking a UI thread on a handler that resumes
                    // on that same thread never wakes up. It is the last batch there will be, so the pending
                    // limit does not apply to it.
                    if (toFlush.Count > 0)
                    {
                        ChainFlush(toFlush);
                    }
                }

                pending = _flushChain;
                instanceSends = _instanceSends.ToArray();
            }

            // An instance's plugin hands its last batch over and is done, as the JavaScript SDK flushes without
            // waiting when an instance is destroyed; the plugin it was created from waits for it when closed.
            if (_source != null)
            {
                return;
            }

            try
            {
                if (!Task.WhenAll(instanceSends.Concat(new[] { pending })).Wait(_config.ResolvedCloseTimeout()))
                {
                    _logger?.LogWarning("Tracking flushes did not finish within {Timeout}; closing anyway", _config.ResolvedCloseTimeout());
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "A tracking flush failed while closing: {Message}", ex.Message);
            }
        }

        private void TrackInstanceSend(Task send)
        {
            lock (_lock)
            {
                _instanceSends.Add(send);
            }

            _ = send.ContinueWith(done =>
            {
                lock (_lock)
                {
                    _instanceSends.Remove(done);
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private void Enqueue(TrackingEvent trackingEvent)
        {
            // Built outside the lock: it is only serialisation, and it is the expensive part.
            trackingEvent.DedupeKey = BuildDedupeKey(trackingEvent);

            lock (_lock)
            {
                // Checked inside the lock: outside it an event can arrive between the final drain and
                // the flag being set, and would sit in a buffer nothing will ever flush. Refusing it is
                // the honest answer, so say so rather than accept something that will never be sent.
                if (_closed)
                {
                    _logger?.LogDebug("Tracking event discarded: the plugin is closed");

                    return;
                }

                if (IsRecentlySeen(trackingEvent))
                {
                    return;
                }

                _buffer.Add(trackingEvent);

                if (_buffer.Count < _config.ResolvedBatchSize())
                {
                    if (_timer == null)
                    {
                        var timeout = _config.ResolvedBatchTimeout();
                        _timer = new Timer(ScheduledFlush, null, timeout, Timeout.InfiniteTimeSpan);
                    }

                    return;
                }

                _timer?.Dispose();
                _timer = null;

                QueueFlush(DrainBuffer());
            }
        }

        private void ScheduledFlush(object state)
        {
            lock (_lock)
            {
                if (_closed) return;

                _timer = null;

                var toFlush = DrainBuffer();

                if (toFlush.Count > 0)
                {
                    QueueFlush(toFlush);
                }
            }
        }

        /// <summary>
        /// Adds a batch to the send chain. Must be called while holding <see cref="_lock"/>.
        /// </summary>
        private void QueueFlush(List<TrackingEvent> batch)
        {
            var maxPending = _config.ResolvedMaxPendingBatches();

            if (_pendingBatches >= maxPending)
            {
                // The ingestor is not keeping up. Holding every batch would grow without limit and take
                // the application down with it, so the batch is dropped and said out loud.
                _logger?.LogWarning(
                    "Dropping a tracking batch of {Count} event(s): {Pending} batches are already waiting to be sent",
                    batch.Count, _pendingBatches);

                // Enqueue remembered these as sent. They were not, and an event that keeps recurring keeps
                // its entry fresh, so a hot flag first seen while the queue was full would never be sent.
                foreach (var dropped in batch)
                {
                    Forget(dropped);
                }

                return;
            }

            ChainFlush(batch);
        }

        /// <summary>
        /// Appends a batch to the send chain, to run on the thread pool. Must be called while holding <see cref="_lock"/>.
        /// </summary>
        private void ChainFlush(List<TrackingEvent> batch)
        {
            _pendingBatches++;

            _flushChain = _flushChain.ContinueWith(
                async _ =>
                {
                    var delivered = false;

                    try
                    {
                        delivered = await FlushBatchAsync(batch).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(ex, "Tracking flush failed: {Message}", ex.Message);
                    }
                    finally
                    {
                        lock (_lock)
                        {
                            _pendingBatches--;

                            if (!delivered)
                            {
                                foreach (var failed in batch)
                                {
                                    Forget(failed);
                                }
                            }
                        }
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();

            _source?.TrackInstanceSend(_flushChain);
        }

        /// <summary>
        /// Identifies an event for deduplication: what happened, not when or how often.
        /// </summary>
        /// <remarks>
        /// The event name and its properties, matching the JavaScript SDK. Attributes are left out
        /// unless <see cref="TrackingPluginConfig.DedupeKeyAttributes"/> names some, because an
        /// instance already belongs to one user and has a cache of its own - including them would only
        /// make every event unique again the moment anything unrelated about that user changed.
        /// </remarks>
        private string BuildDedupeKey(TrackingEvent trackingEvent)
        {
            var key = new JObject
            {
                ["eventName"] = trackingEvent.EventName,
                ["properties"] = trackingEvent.Properties
            };

            var identity = _config.DedupeKeyAttributes ?? (IList<string>)Array.Empty<string>();

            foreach (var attribute in identity)
            {
                key["attr:" + attribute] = trackingEvent.Attributes?[attribute];
            }

            return key.ToString(Formatting.None);
        }

        /// <summary>
        /// Whether this event has already been sent recently. Must be called while holding <see cref="_lock"/>.
        /// </summary>
        /// <remarks>
        /// A feature is evaluated wherever it is checked, which in a hot path is every request, and
        /// every evaluation raises an event. Without this the ingestor receives the same fact
        /// thousands of times and the batches behind it queue up.
        /// <para>
        /// Least-recently-used, so a key that keeps being seen keeps its place and a cache full of
        /// one-off events still evicts the oldest first.
        /// </para>
        /// </remarks>
        private bool IsRecentlySeen(TrackingEvent trackingEvent)
        {
            var dedupeKey = trackingEvent.DedupeKey;

            if (_recentEvents.TryGetValue(dedupeKey, out var existing))
            {
                _recentEventOrder.Remove(existing.Node);
                _recentEvents[dedupeKey] = (_recentEventOrder.AddLast(dedupeKey), existing.Occurrence);

                return true;
            }

            trackingEvent.DedupeOccurrence = ++_occurrences;
            _recentEvents[dedupeKey] = (_recentEventOrder.AddLast(dedupeKey), trackingEvent.DedupeOccurrence);

            while (_recentEvents.Count > _config.ResolvedDedupeCacheSize())
            {
                var oldest = _recentEventOrder.First;

                _recentEventOrder.RemoveFirst();
                _recentEvents.Remove(oldest.Value);
            }

            return false;
        }

        /// <summary>
        /// Removes an event from the recently-seen cache, unless the entry now belongs to a later occurrence of
        /// the same event. Must be called while holding <see cref="_lock"/>.
        /// </summary>
        private void Forget(TrackingEvent trackingEvent)
        {
            var dedupeKey = trackingEvent.DedupeKey;

            if (dedupeKey != null
                && _recentEvents.TryGetValue(dedupeKey, out var entry)
                && entry.Occurrence == trackingEvent.DedupeOccurrence)
            {
                _recentEventOrder.Remove(entry.Node);
                _recentEvents.Remove(dedupeKey);
            }
        }

        private List<TrackingEvent> DrainBuffer()
        {
            var result = new List<TrackingEvent>(_buffer);
            _buffer.Clear();
            return result;
        }
        private async Task<bool> FlushBatchAsync(List<TrackingEvent> batch)
        {
            if (batch.Count == 0 || _disabled) return true;

            var url = $"{_config.ResolvedIngestorHost()}/track?client_key={_config.ClientKey}";
            var json = JsonConvert.SerializeObject(batch);

            // Disposed even when the send throws, and the response too - otherwise every batch leaves
            // a request, its content and a response behind for the collector, including when the caller
            // supplied a long-lived HttpClient that keeps them reachable.
            using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
            using (var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content })
            {
                request.Headers.TryAddWithoutValidation("User-Agent", SdkMetadata.UserAgent);

                using (var timeout = new CancellationTokenSource(_config.ResolvedRequestTimeout()))
                using (var response = await _httpClient.SendAsync(request, timeout.Token).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        // The host, not the full URL: the query string carries the client key.
                        _logger?.LogWarning(
                            "Tracking POST to {Host} returned {Status}",
                            _config.ResolvedIngestorHost(), (int)response.StatusCode);
                    }

                    return response.IsSuccessStatusCode;
                }
            }
        }
    }
}
