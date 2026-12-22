using System;
using System.Collections.Generic;
using GrowthBook.Exceptions;
using GrowthBook.Extensions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GrowthBook.Utilities
{
    /// <summary>
    /// Reads the features endpoint response supplied as <see cref="Context.InitialPayload"/>.
    /// </summary>
    internal static class FeaturePayloadParser
    {
        internal sealed class Payload
        {
            public Dictionary<string, Feature> Features { get; set; }
            public JObject SavedGroups { get; set; }
        }

        private sealed class PayloadShape
        {
            public Dictionary<string, Feature> Features { get; set; }
            public string EncryptedFeatures { get; set; }
            public JObject SavedGroups { get; set; }
            public string EncryptedSavedGroups { get; set; }
        }

        /// <exception cref="ArgumentException">The payload cannot be read, carries neither features nor saved
        /// groups, or is encrypted while there is no key.</exception>
        /// <exception cref="DecryptionException">An encrypted section could not be decrypted and read.</exception>
        public static Payload Parse(string json, string decryptionKey)
        {
            PayloadShape shape;

            try
            {
                shape = JsonConvert.DeserializeObject<PayloadShape>(json, JsonUtilities.PayloadSettings);
            }
            catch (Exception ex)
            {
                throw new ArgumentException($"{nameof(Context.InitialPayload)} is not a valid feature payload", "context", ex);
            }

            var payload = new Payload
            {
                Features = Read(shape?.Features, shape?.EncryptedFeatures, decryptionKey, "features"),
                SavedGroups = Read(shape?.SavedGroups, shape?.EncryptedSavedGroups, decryptionKey, "saved groups")
            };

            if (payload.Features is null && payload.SavedGroups is null)
            {
                throw new ArgumentException($"{nameof(Context.InitialPayload)} carries neither features nor saved groups", "context");
            }

            return payload;
        }

        private static T Read<T>(T plain, string encrypted, string decryptionKey, string section) where T : class
        {
            if (encrypted.IsNullOrWhitespace())
            {
                return plain;
            }

            if (decryptionKey.IsNullOrWhitespace())
            {
                throw new ArgumentException($"{nameof(Context.InitialPayload)} carries encrypted {section} but there is no {nameof(Context.DecryptionKey)} to decrypt them with", "context");
            }

            try
            {
                return JsonConvert.DeserializeObject<T>(encrypted.DecryptWith(decryptionKey), JsonUtilities.PayloadSettings)
                    ?? throw new DecryptionException("The decrypted value was empty", null);
            }
            catch (Exception ex)
            {
                // A wrong key decrypts to garbage rather than failing, so it surfaces here as unreadable JSON.
                throw new DecryptionException($"The encrypted {section} in {nameof(Context.InitialPayload)} could not be read, which usually means the {nameof(Context.DecryptionKey)} does not match", ex);
            }
        }
    }
}
