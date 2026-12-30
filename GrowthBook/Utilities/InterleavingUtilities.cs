using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GrowthBook.Utilities
{
    internal static class InterleavingUtilities
    {
        public const string FeaturePrefix = "$interleave:";

        /// <summary>
        /// Reads the interleaving definitions of a payload one at a time, leaving out one that doesn't fit the model so
        /// it costs only its own experiment and never the features it came with.
        /// </summary>
        /// <returns>The definitions that could be read, or null when the payload carried none.</returns>
        public static IDictionary<string, InterleavingDefinition> ReadDefinitions(JToken definitions, ILogger logger)
        {
            if (definitions is null || definitions.Type == JTokenType.Null)
            {
                return null;
            }

            if (!(definitions is JObject byKey))
            {
                logger?.LogWarning("Ignored the interleavings in the payload: expected an object keyed by experiment, found {TokenType}", definitions.Type);

                return null;
            }

            var serializer = JsonSerializer.Create(JsonUtilities.PayloadSettings);
            var read = new Dictionary<string, InterleavingDefinition>();

            foreach (var property in byKey.Properties())
            {
                try
                {
                    read[property.Name] = property.Value.ToObject<InterleavingDefinition>(serializer);
                }
                catch (Exception ex)
                {
                    // The exception's message can quote the value, which may have arrived encrypted, so only its type is logged.
                    logger?.LogWarning("Ignored interleaving '{InterleavingKey}': its definition does not fit the expected shape ({ExceptionType})", property.Name, ex.GetType().Name);
                }
            }

            return read;
        }

        /// <summary>
        /// The rankers of an experiment that can be interleaved: exactly two, with its flag in the same payload.
        /// </summary>
        public static IList<InterleavingVariation> ActiveRankers(FeaturePayload payload, string key)
        {
            InterleavingDefinition definition = null;

            if (key is null
                || payload?.Interleavings is null
                || !payload.Interleavings.TryGetValue(key, out definition)
                || definition?.Variations?.Count != 2
                || payload.Features is null
                || !payload.Features.ContainsKey(FeaturePrefix + key))
            {
                return null;
            }

            return definition.Variations;
        }

        public static IDictionary<string, IList<InterleaveRanker<TConfig>>> GetRankers<TConfig>(FeaturePayload payload, ILogger logger)
        {
            var rankers = new Dictionary<string, IList<InterleaveRanker<TConfig>>>();

            if (payload?.Interleavings is null)
            {
                return rankers;
            }

            foreach (var key in payload.Interleavings.Keys)
            {
                var variations = ActiveRankers(payload, key);

                if (variations is null)
                {
                    continue;
                }

                try
                {
                    rankers[key] = DecodeRankers<TConfig>(key, variations);
                }
                catch (Exception ex)
                {
                    // Not the exception itself: the one inside it can quote the config, which may have arrived encrypted.
                    logger.LogError("Left out an interleaving. {Reason}", ex.Message);
                }
            }

            return rankers;
        }

        public static IList<InterleaveRanker<TConfig>> GetRankersForKey<TConfig>(FeaturePayload payload, string key)
        {
            var variations = ActiveRankers(payload, key);

            return variations is null ? new List<InterleaveRanker<TConfig>>() : DecodeRankers<TConfig>(key, variations);
        }

        private static IList<InterleaveRanker<TConfig>> DecodeRankers<TConfig>(string key, IList<InterleavingVariation> variations)
        {
            var rankers = new List<InterleaveRanker<TConfig>>(variations.Count);

            foreach (var variation in variations)
            {
                TConfig config;

                try
                {
                    config = DecodeConfig<TConfig>(variation);
                }
                catch (Exception ex)
                {
                    throw new JsonSerializationException($"The config of ranker '{variation?.Key}' of interleaving '{key}' does not decode into {typeof(TConfig).Name}", ex);
                }

                rankers.Add(new InterleaveRanker<TConfig>(variation?.Key, config));
            }

            return rankers;
        }

        /// <summary>
        /// Decodes a ranker's config into a new <typeparamref name="TConfig"/>, so no caller shares one with another.
        /// A ranker without a config gets the default.
        /// </summary>
        public static TConfig DecodeConfig<TConfig>(InterleavingVariation variation)
        {
            var config = variation?.Config;

            if (config is null || config.Type == JTokenType.Null || config.Type == JTokenType.Undefined)
            {
                return default;
            }

            if (typeof(JToken).IsAssignableFrom(typeof(TConfig)))
            {
                return (TConfig)(object)config.DeepClone();
            }

            return config.ToObject<TConfig>(JsonSerializer.Create(JsonUtilities.PayloadSettings));
        }
    }
}
