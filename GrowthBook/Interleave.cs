using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace GrowthBook
{
    /// <summary>
    /// One ranker of an interleaving experiment: its key, which is the variation reported on exposures, and its
    /// config decoded into <typeparamref name="TConfig"/>.
    /// </summary>
    public sealed class InterleaveRanker<TConfig>
    {
        public InterleaveRanker(string key, TConfig config)
        {
            Key = key;
            Config = config;
        }

        public string Key { get; }

        public TConfig Config { get; }
    }

    /// <summary>
    /// Configures one interleave call. <typeparamref name="T"/> is the item type and <typeparamref name="TConfig"/>
    /// the ranker config type each ranker's JSON config is decoded into.
    /// </summary>
    public sealed class InterleaveOptions<T, TConfig>
    {
        /// <summary>
        /// The interleaving experiment's key.
        /// </summary>
        public string Key { get; set; }

        /// <summary>
        /// Returns the ranked list for a ranker's config. Called for both rankers at once, so what it shares between
        /// the two calls must be safe for concurrent use. The token is cancelled for the second ranker once the first
        /// has failed.
        /// </summary>
        public Func<TConfig, CancellationToken, Task<IList<T>>> GetList { get; set; }

        /// <summary>
        /// The config <see cref="GetList"/> gets when no ranker's config can be used: the experiment is not in the
        /// payload, or the config of the ranker to serve does not decode into <typeparamref name="TConfig"/>.
        /// </summary>
        public TConfig FallbackConfig { get; set; }

        /// <summary>
        /// Identifies one query or impression and seeds the draft, so reusing it, for example across pages, replays
        /// the same list. Defaults to a random UUID.
        /// </summary>
        public string RankingId { get; set; }

        /// <summary>
        /// False skips interleaving for this call, for example for a sort the user selected, and serves the first
        /// ranker's list.
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// Returns an item's id, which must not be empty. Can be left null for strings, numbers and GUIDs, which are
        /// their own ids, for Json.NET objects with an <c>id</c>, and for types with an <c>Id</c> property or field of
        /// such a kind. An enum or an id type of your own needs it.
        /// </summary>
        public Func<T, string> GetItemId { get; set; }

        /// <summary>
        /// Caps every list returned, interleaved or not. Null means no cap.
        /// </summary>
        public int? MaxItems { get; set; }
    }

    /// <summary>
    /// Why an interleave call served one ranker's list instead of interleaving.
    /// </summary>
    public enum InterleaveReason
    {
        /// <summary>The call disabled interleaving, or the SDK is disabled or in QA mode.</summary>
        Disabled,
        /// <summary>The experiment is not in the payload, or does not have two rankers.</summary>
        NoExperiment,
        /// <summary>The experiment's targeting excludes the user, or its flag is missing or names a ranker.</summary>
        NotTargeted,
        /// <summary>The user has no value for the experiment's hash attribute.</summary>
        NoHashAttribute,
        /// <summary>A ranker's config does not decode into the config type.</summary>
        InvalidConfig,
        /// <summary>The second ranker's list could not be fetched.</summary>
        RankerFailed,
        /// <summary>An item has no id.</summary>
        NoItemId
    }

    /// <summary>
    /// The properties to send with engagement events on an interleaved list, next to the item's id. Both are null
    /// when the list was not interleaved.
    /// </summary>
    public sealed class InterleaveTrackingProps
    {
        [JsonProperty("experiment_id", NullValueHandling = NullValueHandling.Ignore)]
        public string ExperimentId { get; set; }

        [JsonProperty("ranking_id", NullValueHandling = NullValueHandling.Ignore)]
        public string RankingId { get; set; }
    }

    /// <summary>
    /// The outcome of an interleave call.
    /// </summary>
    public sealed class InterleaveResult<T>
    {
        /// <summary>
        /// The list to show, in order. Don't re-sort or filter it.
        /// </summary>
        public IList<T> Result { get; set; }

        /// <summary>
        /// True when <see cref="Result"/> was interleaved from both rankers.
        /// </summary>
        public bool InExperiment { get; set; }

        /// <summary>
        /// The key of the ranker whose list was served when it was not interleaved. Null when interleaved, or when the
        /// fallback config was used.
        /// </summary>
        public string Variation { get; set; }

        /// <summary>
        /// Why <see cref="Result"/> was not interleaved. Null when it was.
        /// </summary>
        public InterleaveReason? Reason { get; set; }

        public string RankingId { get; set; }

        public InterleaveTrackingProps TrackingProps { get; set; } = new InterleaveTrackingProps();

        /// <summary>
        /// The properties to log with an engagement event on one item of the list, such as a click: the item's id
        /// and, when the list was interleaved, the experiment and ranking ids the analysis joins on.
        /// </summary>
        public IDictionary<string, object> GetEventProperties(string itemId)
        {
            var properties = new Dictionary<string, object> { ["item_id"] = itemId };

            if (TrackingProps?.ExperimentId != null)
            {
                properties["experiment_id"] = TrackingProps.ExperimentId;
            }

            if (TrackingProps?.RankingId != null)
            {
                properties["ranking_id"] = TrackingProps.RankingId;
            }

            return properties;
        }
    }

    /// <summary>
    /// One item of an interleaved list.
    /// </summary>
    [JsonObject(NamingStrategyType = typeof(CamelCaseNamingStrategy))]
    public sealed class InterleavedItem
    {
        public string ItemId { get; set; }

        /// <summary>
        /// The key of the ranker that drafted the item. Arbitrary for a tie, since both rankers picked it.
        /// </summary>
        public string Variation { get; set; }

        /// <summary>
        /// The item's zero-based index in the list.
        /// </summary>
        public int Position { get; set; }

        /// <summary>
        /// False for ties, for items left after one ranker ran out and for <see cref="InterleaveOptions{T, TConfig}.MaxItems"/>
        /// fills. The analysis only counts competitive items.
        /// </summary>
        public bool Competitive { get; set; }
    }

    /// <summary>
    /// One interleaved impression.
    /// </summary>
    [JsonObject(NamingStrategyType = typeof(CamelCaseNamingStrategy))]
    public sealed class InterleaveExposure
    {
        /// <summary>
        /// Milliseconds since the Unix epoch.
        /// </summary>
        public long Timestamp { get; set; }

        /// <summary>
        /// The interleaving's tracking key.
        /// </summary>
        public string ExperimentId { get; set; }

        public string RankingId { get; set; }

        public string HashAttribute { get; set; }

        public string HashValue { get; set; }

        public IList<InterleavedItem> Items { get; set; }
    }
}
