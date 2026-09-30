using System.Linq;

namespace GrowthBook
{
    /// <summary>
    /// Where an instance fetches from and which key it presents, for diagnostics,
    /// logging and health checks. Carries no decryption key, so it is safe to log whole.
    /// </summary>
    public sealed class ApiInfo
    {
        internal ApiInfo(string apiHost, string clientKey)
        {
            ApiHost = apiHost;
            ClientKey = clientKey;

            // Trim trailing slashes the same way the refresh worker does, so the
            // reported URLs match the ones actually requested.
            var host = new string((apiHost ?? string.Empty).Reverse().SkipWhile(x => x == '/').Reverse().ToArray());

            FeaturesUrl = $"{host}/api/features/{clientKey}";
            StreamUrl = $"{host}/sub/{clientKey}";
        }

        /// <summary>
        /// The configured host, without a path.
        /// </summary>
        public string ApiHost { get; }

        /// <summary>
        /// The key that authenticates this SDK against that host.
        /// </summary>
        public string ClientKey { get; }

        /// <summary>
        /// The endpoint a feature fetch goes to.
        /// </summary>
        public string FeaturesUrl { get; }

        /// <summary>
        /// The endpoint streaming subscribes to. This SDK serves both from one host.
        /// </summary>
        public string StreamUrl { get; }
    }
}
