using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json;
using GrowthBook.Extensions;
using GrowthBook.Utilities;
using GrowthBook.Providers;
using System.Linq;
using System.IO;
using Microsoft.Extensions.Logging;
using GrowthBook.Api.Extensions;
using GrowthBook.Api.SSE;

namespace GrowthBook.Api
{
    public class FeatureRefreshWorker : IGrowthBookFeatureRefreshWorker, IDisposable
    {
        private readonly ILogger<FeatureRefreshWorker> _logger;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly GrowthBookConfigurationOptions _config;
        private readonly IGrowthBookFeatureCache _cache;
        private readonly LruETagCache _etagCache;
        private readonly string _featuresApiEndpoint;
        private readonly string _serverSentEventsApiEndpoint;
        private volatile bool _isServerSentEventsEnabled;
        private readonly object _sseClientLock = new object();
        private SSEClient _sseClient;
        private bool _isDisposed;
        private readonly Func<Func<Task>, Task> _startConnection = work => Task.Run(work);
        private readonly SemaphoreSlim _cacheWriteLock = new SemaphoreSlim(1, 1);
        private long _cacheWriteSequence;
        private long _cachedSequence;
        private int _warnedAboutUnstoredBandits;
        private int _warnedAboutUnstoredInterleavings;
        private CancellationTokenSource _refreshWorkerCancellation = new CancellationTokenSource();

        public FeatureRefreshWorker(ILogger<FeatureRefreshWorker> logger, IHttpClientFactory httpClientFactory, GrowthBookConfigurationOptions config, IGrowthBookFeatureCache cache)
        {
            _logger = logger;
            _httpClientFactory = httpClientFactory;
            _config = config;
            _cache = cache;
            _etagCache = new LruETagCache(config.EtagCacheSize);

            var hostEndpoint = config.ApiHost;
            var trimmedHostEndpoint = new string(hostEndpoint?.Reverse().SkipWhile(x => x == '/').Reverse().ToArray());

            _featuresApiEndpoint = $"{trimmedHostEndpoint}/api/features/{config.ClientKey}";
            _serverSentEventsApiEndpoint = $"{trimmedHostEndpoint}/sub/{config.ClientKey}";

            _logger.LogDebug("Features GrowthBook API endpoint: \'{FeaturesApiEndpoint}\'", _featuresApiEndpoint);
            _logger.LogDebug("Features GrowthBook API endpoint (Server Sent Events): \'{FeaturesApiEndpoint}\'", _featuresApiEndpoint);
        }

        public void Cancel()
        {
            _refreshWorkerCancellation.Cancel();

            lock (_sseClientLock)
            {
                _sseClient?.Disconnect();
            }
        }

        public async Task<IDictionary<string, Feature>> RefreshCacheFromApi(CancellationToken? cancellationToken = null)
        {
            var sequence = Interlocked.Increment(ref _cacheWriteSequence);

            _logger.LogInformation("Making an HTTP request to the default Features API endpoint \'{FeaturesApiEndpoint}\'", _featuresApiEndpoint);

            var httpClient = _httpClientFactory.CreateClient(ConfiguredClients.DefaultApiClient);

            var response = await httpClient.GetFeaturesFrom(_featuresApiEndpoint, _logger, _config, cancellationToken ?? _refreshWorkerCancellation.Token, _etagCache).ConfigureAwait(false);

            if (response.IsNotModified)
            {
                if (_cache is InMemoryFeatureCache inMemoryCache)
                {
                    await inMemoryCache.RefreshExpiration(cancellationToken).ConfigureAwait(false);
                }

                return await _cache.GetFeatures(cancellationToken).ConfigureAwait(false);
            }

            if (response.Features is null)
            {
                return null;
            }

            if (!await WriteCacheInOrder(new FeaturePayload(response.Features, response.ContextualBandits, response.Interleavings), response.ETag, sequence, cancellationToken ?? _refreshWorkerCancellation.Token).ConfigureAwait(false))
            {
                return await _cache.GetFeatures(cancellationToken).ConfigureAwait(false);
            }

            // Now that the cache has been populated at least once, we need to see if we're allowed
            // to kick off the server sent events listener and make sure we're in the intended mode
            // of operating going forward.

            if (_config.PreferServerSentEvents)
            {
                _isServerSentEventsEnabled = response.IsServerSentEventsEnabled;
                EnsureCorrectRefreshModeIsActive();
            }

            return response.Features;
        }

        private async Task<bool> WriteCacheInOrder(FeaturePayload payload, string etag, long sequence, CancellationToken cancellationToken)
        {
            await _cacheWriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                if (sequence <= _cachedSequence)
                {
                    return false;
                }

                // Stored as one pair, and only by the write that wins, so an overtaken response can replace neither the
                // features nor the weights that belong beside them.
                await StoreInCache(payload, cancellationToken).ConfigureAwait(false);
                _cachedSequence = sequence;

                if (etag != null)
                {
                    _etagCache.Put(_featuresApiEndpoint, etag);
                }

                return true;
            }
            finally
            {
                _cacheWriteLock.Release();
            }
        }

        private void NotifyFeaturesStreamed(FeaturePayload payload)
        {
            var callback = _config?.OnFeaturesStreamed;

            if (callback is null || payload?.Features is null)
            {
                return;
            }

            try
            {
                callback(payload);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The handler for streamed features threw");
            }
        }

        private void EnsureCorrectRefreshModeIsActive()
        {
            lock (_sseClientLock)
            {
                if (_isDisposed)
                {
                    return;
                }

                if (_isServerSentEventsEnabled)
                {
                    if (_sseClient == null || _sseClient.ConnectionStatus == SSEConnectionStatus.Disconnected)
                    {
                        _logger.LogDebug("Server sent events are enabled but not connected, starting SSE client now");
                        StartSSEClient();
                    }
                }
                else
                {
                    if (_sseClient != null && _sseClient.ConnectionStatus != SSEConnectionStatus.Disconnected)
                    {
                        _logger.LogDebug("Server sent events are disabled but client is connected, disconnecting now");
                        _sseClient.Disconnect();
                    }
                }
            }
        }

        private void StartSSEClient()
        {
            try
            {
                _sseClient?.Dispose();
                
                var sseLogger = _logger as ILogger<SSEClient> ?? 
                    new Microsoft.Extensions.Logging.Abstractions.NullLogger<SSEClient>();
                
                var client = new SSEClient(sseLogger, _httpClientFactory, _serverSentEventsApiEndpoint, null, ConfiguredClients.ServerSentEventsApiClient);

                var token = _refreshWorkerCancellation.Token;

                _sseClient = client;
            
                client.AddEventListener(null, async (sseEvent) =>
                {
                    if (sseEvent.HasData)
                    {
                        _logger.LogDebug("Received SSE event: {Data}", sseEvent.Data?.Substring(0, Math.Min(sseEvent.Data?.Length ?? 0, 100)));
                        
                        var sequence = Interlocked.Increment(ref _cacheWriteSequence);

                        // A streamed payload carries contextual bandits like any other, so the definitions have to be
                        // refreshed here too - otherwise a bandit's weights would freeze at whatever the last polled
                        // payload had while its features kept updating.
                        var payload = Extensions.HttpClientExtensions.ParsePayloadFrom(sseEvent.Data, _logger, _config);
                        var streamed = new FeaturePayload(payload.Features, payload.ContextualBandits, payload.Interleavings);

                        if (streamed.Features != null && await WriteCacheInOrder(streamed, null, sequence, _refreshWorkerCancellation.Token).ConfigureAwait(false))
                        {
                            NotifyFeaturesStreamed(streamed);

                            _logger.LogInformation("Cache has been refreshed with server sent event features");
                        }
                    }
                });

                // Add connection status event handlers
                client.ConnectionStatusChanged += (status) =>
                {
                    _logger.LogInformation("SSE connection status changed to: {Status}", status);
                };

                client.ConnectionError += (exception) =>
                {
                    _logger.LogError(exception, "SSE connection error occurred");
                };

                // Start the connection
                _ = _startConnection(async () =>
                {
                    Task connecting;

                    lock (_sseClientLock)
                    {
                        if (_isDisposed || !ReferenceEquals(_sseClient, client))
                        {
                            return;
                        }

                        connecting = client.ConnectAsync(token);
                    }

                    try
                    {
                        await connecting.ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to start SSE client");
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error initializing SSE client");
            }
        }

        /// <summary>
        /// Stores the payload whole when the cache can hold one, and its features alone when it cannot.
        /// </summary>
        private Task StoreInCache(FeaturePayload payload, CancellationToken? cancellationToken)
        {
            if (_cache is IGrowthBookPayloadCache payloadCache)
            {
                return payloadCache.RefreshWith(payload, cancellationToken);
            }

            if (payload.ContextualBandits?.Count > 0 && Interlocked.Exchange(ref _warnedAboutUnstoredBandits, 1) == 0)
            {
                _logger.LogWarning("The payload carries contextual bandits, but the feature cache does not implement {Interface}, so they are not stored and bandit rules use their own weights", nameof(IGrowthBookPayloadCache));
            }

            if (payload.Interleavings?.Count > 0 && Interlocked.Exchange(ref _warnedAboutUnstoredInterleavings, 1) == 0)
            {
                _logger.LogWarning("The payload carries interleavings, but the feature cache does not implement {Interface}, so they are not stored and interleave calls serve the fallback config", nameof(IGrowthBookPayloadCache));
            }

            return _cache.RefreshWith(payload.Features, cancellationToken);
        }

        public void Dispose()
        {
            Cancel();

            lock (_sseClientLock)
            {
                _isDisposed = true;

                _sseClient?.Dispose();
                _sseClient = null;
            }

            _refreshWorkerCancellation?.Dispose();
        }
    }
}
