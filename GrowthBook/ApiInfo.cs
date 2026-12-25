namespace GrowthBook
{
    /// <summary>
    /// The API host and client key features are fetched with, for diagnostics, logging and health checks.
    /// Carries no decryption key, so it is safe to log whole.
    /// </summary>
    public sealed class ApiInfo
    {
        internal const string DefaultApiHost = "https://cdn.growthbook.io";

        /// <summary>
        /// Creates the API info for a host and client key, applying the same default host and empty key rules.
        /// </summary>
        public ApiInfo(string apiHost, string clientKey)
        {
            ApiHost = ResolveApiHost(apiHost);
            ClientKey = clientKey ?? string.Empty;
        }

        internal static string ResolveApiHost(string apiHost) =>
            (string.IsNullOrEmpty(apiHost) ? DefaultApiHost : apiHost).TrimEnd('/');

        /// <summary>
        /// The API host without trailing slashes, or https://cdn.growthbook.io when none is set.
        /// </summary>
        public string ApiHost { get; }

        /// <summary>
        /// The client key, or an empty string when none is set.
        /// </summary>
        public string ClientKey { get; }
    }
}
