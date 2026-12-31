using System;
using System.Collections.Generic;
using System.Linq;
using GrowthBook.Services;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace GrowthBook
{
    /// <summary>
    /// Represents a parameter object passed into the GrowthBook constructor.
    /// </summary>
    [JsonObject(NamingStrategyType = typeof(CamelCaseNamingStrategy))]
    public class Context
    {
        /// <summary>
        /// Creates a new Context with optional user attributes.
        /// </summary>
        /// <param name="attributes">User attributes as IDictionary</param>
        public Context(IDictionary<string, object> attributes = null)
        {
            Attributes = attributes != null ? JObject.FromObject(attributes) : new JObject();
        }

        /// <summary>
        /// Creates a new Context with optional user attributes.
        /// </summary>
        /// <param name="attributes">User attributes as anonymous object</param>
        public Context(object attributes)
        {
            Attributes = attributes != null ? JObject.FromObject(attributes) : new JObject();
        }

        /// <summary>
        /// Creates a new Context instance.
        /// </summary>
        public Context()
        {
            Attributes = new JObject();
        }
        /// <summary>
        /// Switch to globally disable all experiments. Default true.
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// The GrowthBook API Host. Optional.
        /// </summary>
        public string ApiHost { get; set; }

        /// <summary>
        /// The key used to fetch features from the GrowthBook API. Optional.
        /// </summary>
        public string ClientKey { get; set; }

        /// <summary>
        /// The key used to decrypt encrypted features from the API. Optional.
        /// </summary>
        public string DecryptionKey { get; set; }

        /// <summary>
        /// Map of user attributes that are used to assign variations.
        /// </summary>
        public JObject Attributes { get; set; } = new JObject();

        /// <summary>
        /// The user's remote saved groups, for example from your back end's resolver. Takes precedence over a
        /// <c>__gb_remoteGroupIds</c> attribute.
        /// </summary>
        /// <remarks>
        /// Leave this null rather than empty when the groups have not been resolved. GrowthBook writes "not in group"
        /// rules so that they fail while the IDs are missing, but an empty list says the user was checked and belongs
        /// to none, so every one of those rules passes.
        /// </remarks>
        public IList<string> RemoteGroupIds { get; set; }

        /// <summary>
        /// The URL of the current page.
        /// </summary>
        public string Url { get; set; }

        /// <summary>
        /// Feature definitions (usually pulled from an API or cache).
        /// </summary>
        public IDictionary<string, Feature> Features { get; set; } = new Dictionary<string, Feature>();

                /// <summary>
        /// Feature definitions (usually pulled from an API or cache).
        /// </summary>
        public IDictionary<string, Feature> ForcedFeatures { get; set; } = new Dictionary<string, Feature>();


        /// <summary>
        /// Experiment definitions.
        /// </summary>
        public IList<Experiment> Experiments { get; set; }

        /// <summary>
        /// Service for using sticky buckets.
        /// </summary>
        public IStickyBucketService StickyBucketService { get; set; }

        /// <summary>
        /// The assignment docs for sticky bucket usage. Optional.
        /// </summary>
        public IDictionary<string, StickyAssignmentsDocument> StickyBucketAssignmentDocs { get; set; } = new Dictionary<string, StickyAssignmentsDocument>();

        /// <summary>
        /// Feature definitions that have been encrypted. Requires that the <see cref="DecryptionKey"/> property
        /// be set in order for the <see cref="GrowthBook"/> class to decrypt them for use.
        /// </summary>
        public string EncryptedFeatures { get; set; }

        /// <summary>
        /// Force specific experiments to always assign a specific variation (used for QA).
        /// </summary>
        public IDictionary<string, int> ForcedVariations { get; set; } = new Dictionary<string, int>();

        /// <summary>
        /// Gets groups that have been saved, if any.
        /// </summary>
        public JObject SavedGroups { get; set; }

        /// <summary>
        /// Contextual bandit definitions, keyed by the reference a feature rule points at.
        /// </summary>
        /// <remarks>
        /// A rule carrying a <see cref="FeatureRule.ContextualBanditRef"/> is bucketed with the weights of whichever
        /// leaf matches the user, instead of the rule's own marginal weights. The definitions that came with the
        /// loaded features are consulted first, so these only answer for a reference the payload does not carry.
        /// </remarks>
        public IDictionary<string, ContextualBanditDefinition> ContextualBandits { get; set; }

        /// <summary>
        /// Interleaving definitions to serve with <see cref="Features"/>, keyed by experiment key. Loaded features
        /// replace both.
        /// </summary>
        public IDictionary<string, InterleavingDefinition> Interleavings { get; set; }

        /// <summary>
        /// If true, random assignment is disabled and only explicitly forced variations are used.
        /// </summary>
        public bool QaMode { get; set; } = false;

        /// <summary>
        /// Callback function used for tracking Experiment assignment.
        /// </summary>
        public Action<Experiment, ExperimentResult> TrackingCallback { get; set; }

        /// <summary>
        /// Called once for every interleaved impression, before the interleave call returns, on whichever thread
        /// finished fetching the rankers' lists. Use to report exposures to your analytics system.
        /// </summary>
        public Action<InterleaveExposure> InterleaveExposureCallback { get; set; }

        /// <summary>
        /// A repository implementation for retrieving and caching features that will override
        /// the default implementation. Optional.
        /// </summary>
        public IGrowthBookFeatureRepository FeatureRepository { get; set; }

        /// <summary>
        /// A cache implementation that overrides the default <see cref="Api.InMemoryFeatureCache"/>.
        /// Use this to provide a custom cache such as <see cref="Api.FileBasedFeatureCache"/> or a Redis-backed implementation. Optional.
        /// </summary>
        public IGrowthBookFeatureCache FeatureCache { get; set; }

        /// <summary>
        /// A logger factory implementation that will enable logging throughout the SDK. Optional.
        /// </summary>
        public ILoggerFactory LoggerFactory { get; set; }

        /// <summary>
        /// Not used: the SDK never read it. To keep features on disk, pass the directory to
        /// <see cref="Api.FileBasedFeatureCache"/> and set that as <see cref="FeatureCache"/>.
        /// </summary>
        [Obsolete("Never read by the SDK. Pass the directory to FileBasedFeatureCache and set it as Context.FeatureCache instead.")]
        public string CachePath { get; set; }

        /// <summary>
        /// Enable remote evaluation of features. When true, the SDK will send user attributes
        /// to the server for evaluation instead of evaluating features locally.
        /// Cannot be used with encryption or GrowthBook Cloud.
        /// </summary>
        public bool RemoteEval { get; set; } = false;

        /// <summary>
        /// List of attribute keys to include in cache key generation for remote evaluation.
        /// When specified, remote evaluation will only be triggered when these specific
        /// attributes change. If null, all attribute changes will trigger remote evaluation.
        /// Only used when RemoteEval is true.
        /// </summary>
        public string[] CacheKeyAttributes { get; set; }

        /// <summary>
        /// Sets user attributes from an IDictionary.
        /// </summary>
        /// <param name="attributes">User attributes as IDictionary</param>
        public void SetAttributes(IDictionary<string, object> attributes)
        {
            Attributes = attributes != null ? JObject.FromObject(attributes) : new JObject();
        }

        /// <summary>
        /// Sets user attributes from an anonymous object.
        /// </summary>
        /// <param name="attributes">User attributes as anonymous object</param>
        public void SetAttributes(object attributes)
        {
            Attributes = attributes != null ? JObject.FromObject(attributes) : new JObject();
        }

        /// <summary>
        /// Creates a deep copy of this Context instance.
        /// </summary>
        /// <returns>A new Context instance with copied values</returns>
        public Context Clone()
        {
            var cloned = new Context
            {
                Enabled = this.Enabled,
                ApiHost = this.ApiHost,
                ClientKey = this.ClientKey,
                DecryptionKey = this.DecryptionKey,
                Attributes = this.Attributes?.DeepClone() as JObject ?? new JObject(),
                RemoteGroupIds = this.RemoteGroupIds?.ToList(),
                Url = this.Url,
                Features = new Dictionary<string, Feature>(this.Features ?? new Dictionary<string, Feature>()),
                Experiments = this.Experiments?.ToList(),
                StickyBucketService = this.StickyBucketService,
                StickyBucketAssignmentDocs = new Dictionary<string, StickyAssignmentsDocument>(this.StickyBucketAssignmentDocs ?? new Dictionary<string, StickyAssignmentsDocument>()),
                EncryptedFeatures = this.EncryptedFeatures,
                ForcedVariations = new Dictionary<string, int>(this.ForcedVariations ?? new Dictionary<string, int>()),
                SavedGroups = this.SavedGroups?.DeepClone() as JObject,
                ContextualBandits = this.ContextualBandits == null
                    ? null
                    : new Dictionary<string, ContextualBanditDefinition>(this.ContextualBandits),
                Interleavings = this.Interleavings == null
                    ? null
                    : new Dictionary<string, InterleavingDefinition>(this.Interleavings),
                QaMode = this.QaMode,
                TrackingCallback = this.TrackingCallback,
                InterleaveExposureCallback = this.InterleaveExposureCallback,
                FeatureRepository = this.FeatureRepository,
                FeatureCache = this.FeatureCache,
                LoggerFactory = this.LoggerFactory,
#pragma warning disable CS0618 // Copied so that a clone still reads back what the caller set.
                CachePath = this.CachePath,
#pragma warning restore CS0618
                RemoteEval = this.RemoteEval,
                CacheKeyAttributes = this.CacheKeyAttributes?.ToArray(),
                ForcedFeatures = this.ForcedFeatures
            };
            return cloned;
        }
    }
}
