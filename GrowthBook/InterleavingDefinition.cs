using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace GrowthBook
{
    /// <summary>
    /// One ranker of an interleaving experiment as the payload carries it.
    /// </summary>
    [JsonObject(NamingStrategyType = typeof(CamelCaseNamingStrategy))]
    public class InterleavingVariation
    {
        /// <summary>
        /// The variation reported on exposures.
        /// </summary>
        public string Key { get; set; }

        /// <summary>
        /// The ranker's config as authored in GrowthBook, decoded into the caller's config type on use.
        /// </summary>
        public JToken Config { get; set; }
    }

    /// <summary>
    /// An interleaving experiment as the payload carries it, keyed by the experiment's key. Whether a user takes part
    /// is decided by the payload's <c>$interleave:&lt;key&gt;</c> feature.
    /// </summary>
    [JsonObject(NamingStrategyType = typeof(CamelCaseNamingStrategy))]
    public class InterleavingDefinition
    {
        /// <summary>
        /// The experiment id reported on exposures.
        /// </summary>
        public string TrackingKey { get; set; }

        /// <summary>
        /// The attribute that identifies the user on exposures.
        /// </summary>
        public string HashAttribute { get; set; }

        /// <summary>
        /// Seeds the draft together with the ranking id.
        /// </summary>
        public string Seed { get; set; }

        /// <summary>
        /// The rankers, the control first. An experiment is only interleaved with exactly two.
        /// </summary>
        public IList<InterleavingVariation> Variations { get; set; }
    }
}
