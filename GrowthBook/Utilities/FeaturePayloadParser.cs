using System;
using System.Collections.Generic;
using GrowthBook.Exceptions;
using GrowthBook.Extensions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GrowthBook.Utilities
{
    /// <summary>
    /// Reads a features endpoint response that was supplied inline rather than fetched.
    /// </summary>
    internal static class FeaturePayloadParser
    {
        internal sealed class Payload
        {
            public IDictionary<string, Feature> Features { get; set; }
            public JObject SavedGroups { get; set; }
        }

        private sealed class PayloadShape
        {
            public Dictionary<string, Feature> Features { get; set; }
            public string EncryptedFeatures { get; set; }
            public JObject SavedGroups { get; set; }
            public string EncryptedSavedGroups { get; set; }
        }

        /// <summary>
        /// Parses a payload, decrypting the encrypted sections when a key is available.
        /// </summary>
        /// <exception cref="ArgumentException">The payload is not usable, so startup fails rather than
        /// silently continuing with no features.</exception>
        /// <exception cref="DecryptionException">An encrypted section could not be decrypted and read.</exception>
        public static Payload Parse(string json, string decryptionKey, string parameterName)
        {
            PayloadShape shape;

            try
            {
                shape = JsonConvert.DeserializeObject<PayloadShape>(json);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"{parameterName} is not valid JSON", parameterName, ex);
            }

            if (shape is null)
            {
                throw new ArgumentException($"{parameterName} is empty", parameterName);
            }

            return new Payload
            {
                Features = ReadFeatures(shape, decryptionKey, parameterName),
                SavedGroups = ReadSavedGroups(shape, decryptionKey, parameterName)
            };
        }

        private static IDictionary<string, Feature> ReadFeatures(PayloadShape shape, string decryptionKey, string parameterName)
        {
            if (shape.EncryptedFeatures.IsNullOrWhitespace())
            {
                return shape.Features;
            }

            if (decryptionKey.IsNullOrWhitespace())
            {
                throw new ArgumentException($"{parameterName} carries encrypted features but no DecryptionKey was set", parameterName);
            }

            return Decrypt<Dictionary<string, Feature>>(shape.EncryptedFeatures, decryptionKey, parameterName, "features");
        }

        private static JObject ReadSavedGroups(PayloadShape shape, string decryptionKey, string parameterName)
        {
            if (shape.EncryptedSavedGroups.IsNullOrWhitespace())
            {
                return shape.SavedGroups;
            }

            if (decryptionKey.IsNullOrWhitespace())
            {
                throw new ArgumentException($"{parameterName} carries encrypted saved groups but no DecryptionKey was set", parameterName);
            }

            return Decrypt<JObject>(shape.EncryptedSavedGroups, decryptionKey, parameterName, "saved groups");
        }

        private static T Decrypt<T>(string encrypted, string decryptionKey, string parameterName, string section)
        {
            string decrypted;

            try
            {
                decrypted = encrypted.DecryptWith(decryptionKey);
            }
            catch (Exception ex)
            {
                throw new DecryptionException($"The encrypted {section} in {parameterName} could not be decrypted", ex);
            }

            try
            {
                return JsonConvert.DeserializeObject<T>(decrypted);
            }
            catch (JsonException ex)
            {
                // A wrong key decrypts to garbage rather than failing, so it surfaces here as unreadable JSON.
                throw new DecryptionException(
                    $"The encrypted {section} in {parameterName} could not be decrypted into readable JSON, which usually means the DecryptionKey does not match",
                    ex);
            }
        }
    }
}
