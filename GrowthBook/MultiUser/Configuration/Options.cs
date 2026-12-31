using System;
using System.Collections.Generic;
using System.Net.Http;
using GrowthBook.Services;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace GrowthBook.MultiUser.Configuration
{
    /// <summary>Singleton client for multiuser feature flagging. Register as a singleton in DI.</summary>
    public class Options
    {
        /// <summary>The GrowthBook SDK key used to fetch features from the API.</summary>
        public string ClientKey { get; set; }

        /// <summary>The GrowthBook API host. Defaults to https://cdn.growthbook.io.</summary>
        public string ApiHost { get; set; } = "https://cdn.growthbook.io";

        /// <summary>Optional decryption key. If set, the features payload is expected to be encrypted.</summary>
        public string DecryptionKey { get; set; }

        /// <summary>Whether all experiments are globally enabled. Set to false to disable all experiments. Defaults to true.</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>If true, random assignment is disabled and only explicitly forced variations are used.</summary>
        public bool QaMode { get; set; }

        /// <summary>Attributes applied to every user evaluation. Per-request <see cref="UserContext.Attributes"/> take precedence.</summary>
        public JObject GlobalAttributes { get; set; }

        /// <summary>
        /// Saved group definitions, used by <c>$inGroup</c> and <c>$notInGroup</c> conditions.
        /// </summary>
        /// <remarks>
        /// Without these, every condition that names a saved group evaluates to false for every
        /// user - the feature targets correctly in the dashboard and silently does not here.
        /// <para>
        /// They have to be supplied because the feature payload does not surface them: the
        /// repository returns features alone, so there is nowhere for the <c>savedGroups</c> the API
        /// sends to arrive. The JavaScript SDK takes them from the payload and keeps them in its
        /// options, which is where this should end up once the repository can hand over more than
        /// the features.
        /// </para>
        /// </remarks>
        public JObject SavedGroups { get; set; }

        /// <summary>Force specific experiments to always assign a specific variation for all users. Used for QA.</summary>
        public IDictionary<string, int> GlobalForcedVariations { get; set; }

        /// <summary>
        /// Contextual bandit definitions, keyed by the reference a feature rule points at. The definitions that came
        /// with the loaded features are consulted first, so these only answer for a reference the payload does not
        /// carry.
        /// </summary>
        public IDictionary<string, ContextualBanditDefinition> ContextualBandits { get; set; }

        /// <summary>Logger factory for internal diagnostics. If not set, a no-op logger is used.</summary>
        public ILoggerFactory LoggerFactory { get; set; }

        /// <summary>Custom feature repository. If set, <see cref="ClientKey"/> and <see cref="ApiHost"/> are ignored.</summary>
        public IGrowthBookFeatureRepository FeatureRepository { get; set; }

        /// <summary>
        /// Enable background streaming updates via SSE. When true, and the GrowthBook API supports streaming for
        /// this key, the client keeps a connection to the streaming endpoint and installs each update it receives.
        /// Without it, features change only when <see cref="GrowthBookClient.RefreshFeaturesAsync"/> is called.
        /// Defaults to false (opt-in), consistent with the single-user <see cref="Context.BackgroundSync"/>.
        /// </summary>
        public bool BackgroundSync { get; set; } = false;

        /// <summary>
        /// How long in seconds a fetched feature set is reused by <see cref="GrowthBookClient.InitializeAsync"/>.
        /// An expired cache does not refresh anything by itself. Defaults to 60.
        /// </summary>
        public int CacheExpirationInSeconds { get; set; } = 60;

        /// <summary>
        /// Timeout in seconds for HTTP requests to the GrowthBook API (both polling and SSE).
        /// Defaults to 60.
        /// </summary>
        public int HttpRequestTimeoutInSeconds { get; set; } = 60;

        /// <summary>
        /// Creates the HTTP clients the default repository fetches with, so tests can answer its requests without a
        /// network. Unset, the repository creates its own.
        /// </summary>
        internal IHttpClientFactory HttpClientFactory { get; set; }

        /// <summary>
        /// Invoked when a user is assigned to an experiment variation. Use to report to your analytics system.
        /// An assignment is reported once per evaluation call; to report it once per request however many
        /// evaluations it makes, give each <see cref="UserContext"/> a
        /// <see cref="UserContext.TrackedExperiments"/> set that lives as long as the request.
        /// </summary>
        public Action<Experiment, ExperimentResult> TrackingCallback { get; set; }

        /// <summary>
        /// Called once for every interleaved impression, before the interleave call returns, on whichever thread
        /// finished fetching the rankers' lists. Use to report exposures to your analytics system.
        /// </summary>
        public Action<InterleaveExposure> InterleaveExposureCallback { get; set; }

        /// <summary>Service that provides sticky bucketing to ensure consistent experiment assignments across sessions.</summary>
        public IStickyBucketService StickyBucketService { get; set; }
    
        /// <summary>
        /// Whether a failed first load should stop the client being created.
        /// </summary>
        /// <remarks>
        /// False by default: a feature API that is down, rejecting the key or answering without features at
        /// startup should not take the application down with it, so the client is created and serves default
        /// values. It does not recover on its own - nothing refreshes until something calls
        /// <see cref="MultiUser.GrowthBookClient.RefreshFeaturesAsync"/>, and streaming only starts after a load
        /// has succeeded - so the failure is logged as an error rather than a warning. Once a refresh succeeds,
        /// <see cref="BackgroundSync"/> keeps the features current from then on.
        /// <para>
        /// Set to true where starting without features is worse than not starting: the client is disposed and a
        /// <see cref="Exceptions.FeatureLoadException"/>, or the exception the load threw, is rethrown.
        /// </para>
        /// </remarks>
        public bool ThrowOnInitializationFailure { get; set; }

        /// <summary>
        /// A copy, so that handing these options to a client does not tie the caller's instance to it.
        /// </summary>
        internal Options Clone() => new Options
        {
            ClientKey = ClientKey,
            ApiHost = ApiHost,
            DecryptionKey = DecryptionKey,
            Enabled = Enabled,
            QaMode = QaMode,
            GlobalAttributes = GlobalAttributes?.DeepClone() as JObject,
            SavedGroups = SavedGroups?.DeepClone() as JObject,
            GlobalForcedVariations = GlobalForcedVariations is null
                ? null
                : new Dictionary<string, int>(GlobalForcedVariations),
            ContextualBandits = ContextualBandits is null
                ? null
                : new Dictionary<string, ContextualBanditDefinition>(ContextualBandits),
            LoggerFactory = LoggerFactory,
            FeatureRepository = FeatureRepository,
            BackgroundSync = BackgroundSync,
            CacheExpirationInSeconds = CacheExpirationInSeconds,
            HttpRequestTimeoutInSeconds = HttpRequestTimeoutInSeconds,
            HttpClientFactory = HttpClientFactory,
            TrackingCallback = TrackingCallback,
            InterleaveExposureCallback = InterleaveExposureCallback,
            StickyBucketService = StickyBucketService,
            ThrowOnInitializationFailure = ThrowOnInitializationFailure
        };
}
}
