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
    public class FeatureRefreshWorker : IGrowthBookFeatureRefreshWorker, IStreamingStatusSource, IDisposable
    {
        private sealed class FeaturesResponse
        {
            public int FeatureCount => Features?.Count ?? 0;
            public Dictionary<string, Feature> Features { get; set; }
            public string EncryptedFeatures { get; set; }
        }

        private readonly ILogger<FeatureRefreshWorker> _logger;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly GrowthBookConfigurationOptions _config;
        private readonly IGrowthBookFeatureCache _cache;
        private readonly LruETagCache _etagCache;
        private readonly string _featuresApiEndpoint;
        private readonly string _serverSentEventsApiEndpoint;
        private volatile bool _isServerSentEventsEnabled;
        private readonly object _sseClientLock = new object();
        private readonly object _statusLock = new object();
        private SSEClient _sseClient;
        private bool _isDisposed;
        private readonly Func<Func<Task>, Task> _startConnection = work => Task.Run(work);
        private readonly SemaphoreSlim _cacheWriteLock = new SemaphoreSlim(1, 1);
        private long _cacheWriteSequence;
        private long _cachedSequence;
        private CancellationTokenSource _refreshWorkerCancellation = new CancellationTokenSource();
        private StreamingStatus _streamingStatus;
        private readonly ConcurrentDictionary<string, bool> _reportedStreamingReasons = new ConcurrentDictionary<string, bool>();

        public FeatureRefreshWorker(ILogger<FeatureRefreshWorker> logger, IHttpClientFactory httpClientFactory, GrowthBookConfigurationOptions config, IGrowthBookFeatureCache cache)
        {
            _logger = logger;
            _httpClientFactory = httpClientFactory;
            _config = config;
            _cache = cache;
            _etagCache = new LruETagCache(config.EtagCacheSize);
            _streamingStatus = config.PreferServerSentEvents ? StreamingStatus.Pending : StreamingStatus.Disabled;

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

            if (_config.PreferServerSentEvents)
            {
                ReportStopped();
            }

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

            if (!await WriteCacheInOrder(response.Features, response.ETag, sequence, cancellationToken ?? _refreshWorkerCancellation.Token).ConfigureAwait(false))
            {
                return await _cache.GetFeatures(cancellationToken).ConfigureAwait(false);
            }

            // Now that the cache has been populated at least once, we need to see if we're allowed
            // to kick off the server sent events listener and make sure we're in the intended mode
            // of operating going forward.

            if (_config.PreferServerSentEvents)
            {
                _isServerSentEventsEnabled = response.IsServerSentEventsEnabled;

                if (!_isServerSentEventsEnabled)
                {
                    ReportStreamingUnavailable("the API did not report support for server sent events");
                }

                EnsureCorrectRefreshModeIsActive();
            }

            return response.Features;
        }

        private async Task<bool> WriteCacheInOrder(IDictionary<string, Feature> features, string etag, long sequence, CancellationToken cancellationToken)
        {
            await _cacheWriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                if (sequence <= _cachedSequence)
                {
                    return false;
                }

                await _cache.RefreshWith(features, cancellationToken).ConfigureAwait(false);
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

        private void NotifyFeaturesStreamed(IDictionary<string, Feature> features)
        {
            var callback = _config?.OnFeaturesStreamed;

            if (callback is null || features is null)
            {
                return;
            }

            try
            {
                callback(features);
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

                lock (_statusLock)
                {
                    _sseClient = client;
                }

                var hasConnected = false;
                Exception lastConnectionError = null;
            
                client.AddEventListener(null, async (sseEvent) =>
                {
                    if (sseEvent.HasData)
                    {
                        _logger.LogDebug("Received SSE event: {Data}", sseEvent.Data?.Substring(0, Math.Min(sseEvent.Data?.Length ?? 0, 100)));
                        
                        var sequence = Interlocked.Increment(ref _cacheWriteSequence);
                        var features = GetFeaturesFrom(sseEvent.Data);

                        if (features != null && await WriteCacheInOrder(features, null, sequence, _refreshWorkerCancellation.Token).ConfigureAwait(false))
                        {
                            NotifyFeaturesStreamed(features);

                            _logger.LogInformation("Cache has been refreshed with server sent event features");
                        }
                    }
                });

                // Add connection status event handlers
                client.ConnectionStatusChanged += (status) =>
                {
                    _logger.LogInformation("SSE connection status changed to: {Status}", status);

                    lock (_statusLock)
                    {
                        if (!ReferenceEquals(Volatile.Read(ref _sseClient), client)
                            || token.IsCancellationRequested
                            || (!_isServerSentEventsEnabled && status != SSEConnectionStatus.Disconnected))
                        {
                            return;
                        }

                        switch (status)
                        {
                            case SSEConnectionStatus.Connected:
                                hasConnected = true;
                                Volatile.Write(ref _streamingStatus, StreamingStatus.Active);
                                break;

                            case SSEConnectionStatus.Disconnected:
                                ReportDisconnected();
                                break;

                            case SSEConnectionStatus.Reconnecting:
                                if (hasConnected)
                                {
                                    ReportStreamingUnavailable("the connection dropped and is being retried", warn: false);
                                }
                                else
                                {
                                    ReportStreamingUnavailable("the connection could not be opened", lastConnectionError);
                                }
                                break;

                            case SSEConnectionStatus.Failed:
                                ReportStreamingUnavailable("the connection failed and will not be retried");
                                break;
                        }
                    }
                };

                client.ConnectionError += (exception) =>
                {
                    lastConnectionError = exception;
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

                        ReportStreamingUnavailable("the connection could not be opened", ex);
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error initializing SSE client");

                lock (_statusLock)
                {
                    _sseClient = null;
                }

                ReportStreamingUnavailable("the client could not be created", ex);
            }
        }

        /// <inheritdoc />
        public StreamingStatus StreamingStatus => Volatile.Read(ref _streamingStatus);

        /// <summary>
        /// Reports a closed connection, without discarding a more specific reason already recorded.
        /// </summary>
        private void ReportDisconnected()
        {
            if (Volatile.Read(ref _streamingStatus).State == StreamingState.Unavailable)
            {
                return;
            }

            ReportStreamingUnavailable("the connection is closed", warn: false);
        }

        private void ReportStopped()
        {
            lock (_statusLock)
            {
                Volatile.Write(ref _streamingStatus, StreamingStatus.Unavailable("the refresh worker was stopped"));
            }
        }

        private void ReportStreamingUnavailable(string reason, Exception exception = null, bool warn = true)
        {
            lock (_statusLock)
            {
                if (_refreshWorkerCancellation.IsCancellationRequested)
                {
                    return;
                }

                if (warn && _config.StreamingRequested && _reportedStreamingReasons.TryAdd(reason, true))
                {
                    _logger.LogWarning(exception, "Streaming is enabled, but not active: {Reason}. Features will not be updated in the background.", reason);
                }

                Volatile.Write(ref _streamingStatus, StreamingStatus.Unavailable(exception is null ? reason : $"{reason} ({exception.Message})"));
            }
        }


        private IDictionary<string, Feature> GetFeaturesFrom(string json)
        {
            var featuresResponse = JsonConvert.DeserializeObject<FeaturesResponse>(json, JsonUtilities.PayloadSettings);

            if (featuresResponse.EncryptedFeatures.IsNullOrWhitespace())
            {
                _logger.LogInformation("API response JSON contained no encrypted features, returning \'{FeaturesResponseFeatureCount}\' unencrypted features", featuresResponse.FeatureCount);
                return featuresResponse.Features;
            }

            _logger.LogInformation("API response JSON contained encrypted features, decrypting them now");

            var decryptedFeaturesJson = featuresResponse.EncryptedFeatures.DecryptWith(_config.DecryptionKey);

            _logger.LogDebug("Decrypted the features payload into \'{CharacterCount}\' characters of JSON", decryptedFeaturesJson?.Length ?? 0);

            return JsonConvert.DeserializeObject<Dictionary<string, Feature>>(decryptedFeaturesJson, JsonUtilities.PayloadSettings);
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
