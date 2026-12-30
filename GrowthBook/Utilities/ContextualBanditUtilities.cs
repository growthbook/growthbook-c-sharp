using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GrowthBook.Utilities
{
    internal static class ContextualBanditUtilities
    {
        /// <summary>
        /// Reads the contextual bandit definitions of a payload one at a time. A definition that doesn't fit the model
        /// is left out, so it costs only the rules that reference it, which then use their own weights, and never the
        /// features it came with.
        /// </summary>
        /// <returns>The definitions that could be read, or null when the payload carried none.</returns>
        public static IDictionary<string, ContextualBanditDefinition> ReadDefinitions(JToken definitions, ILogger logger)
        {
            if (definitions is null || definitions.Type == JTokenType.Null)
            {
                return null;
            }

            if (!(definitions is JObject byReference))
            {
                logger?.LogWarning("Ignored the contextual bandits in the payload: expected an object keyed by reference, found {TokenType}", definitions.Type);

                return null;
            }

            var serializer = JsonSerializer.Create(JsonUtilities.PayloadSettings);
            var read = new Dictionary<string, ContextualBanditDefinition>();

            foreach (var property in byReference.Properties())
            {
                try
                {
                    read[property.Name] = property.Value.ToObject<ContextualBanditDefinition>(serializer);
                }
                catch (Exception ex)
                {
                    // The exception's message can quote the value, which may have arrived encrypted, so only its type is logged.
                    logger?.LogWarning("Ignored contextual bandit '{ContextualBanditRef}': its definition does not fit the expected shape ({ExceptionType}), so the rules referencing it use their own weights", property.Name, ex.GetType().Name);
                }
            }

            return read;
        }
    }
}
