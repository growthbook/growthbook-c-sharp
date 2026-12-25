using Newtonsoft.Json;

namespace GrowthBook.Utilities
{
    internal static class JsonUtilities
    {
        /// <summary>
        /// Settings for reading a features payload. Json.NET reads ISO 8601 strings as dates by default, which
        /// loses their original text; conditions compare strings as text, so timestamps are kept as strings.
        /// </summary>
        public static readonly JsonSerializerSettings PayloadSettings = new JsonSerializerSettings
        {
            DateParseHandling = DateParseHandling.None
        };

        /// <summary>
        /// Writes the SDK's models back out as a payload. Its own serializer, so the host's
        /// JsonConvert.DefaultSettings cannot change what is exported, and members the model holds no value for are
        /// left out: an SDK reading the payload takes a rule with a force key for a force rule, whatever the value.
        /// </summary>
        public static readonly JsonSerializer PayloadWriter = JsonSerializer.Create(new JsonSerializerSettings
        {
            NullValueHandling = NullValueHandling.Ignore
        });
    }
}
