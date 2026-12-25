using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;

namespace GrowthBook.Api
{
    public class HttpClientFactory : IHttpClientFactory
    {
        // HttpClient rejects a timeout of more than int.MaxValue milliseconds.
        private const int MaxRequestTimeoutInSeconds = int.MaxValue / 1000;

        private readonly TimeSpan _requestTimeout;

        /// <summary>
        /// Creates a factory whose clients give up on a request after the given time.
        /// </summary>
        /// <param name="requestTimeoutInSeconds">The timeout in seconds, or 0 for no limit.</param>
        /// <exception cref="ArgumentOutOfRangeException">
        /// The timeout is negative or larger than <see cref="HttpClient"/> supports.
        /// </exception>
        public HttpClientFactory(int requestTimeoutInSeconds = 60)
        {
            if (requestTimeoutInSeconds < 0 || requestTimeoutInSeconds > MaxRequestTimeoutInSeconds)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(requestTimeoutInSeconds),
                    requestTimeoutInSeconds,
                    $"The HTTP request timeout must be between 0 (no limit) and {MaxRequestTimeoutInSeconds} seconds");
            }

            _requestTimeout = requestTimeoutInSeconds == 0
                ? Timeout.InfiniteTimeSpan
                : TimeSpan.FromSeconds(requestTimeoutInSeconds);
        }

        /// <inheritdoc/>
        public HttpClient CreateClient(string clientName)
        {
            switch (clientName)
            {
                case ConfiguredClients.DefaultApiClient: return CreateClient(ConfigureAsDefault);
                case ConfiguredClients.ServerSentEventsApiClient: return CreateClient(ConfigureAsServerSentEvents);
                default:
                    throw new ArgumentOutOfRangeException(nameof(clientName), $"Unknown HTTP client '{clientName}' cannot be created");
            };
        }

        private HttpClient ConfigureAsDefault(HttpClient client)
        {
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");

            return client;
        }

        private HttpClient ConfigureAsServerSentEvents(HttpClient client)
        {
            var acceptHeader = client.DefaultRequestHeaders.Accept;

            acceptHeader.ParseAdd("application/json; q=0.5");
            acceptHeader.ParseAdd("text/event-stream");

            return client;
        }

        protected internal virtual HttpClient CreateClient(Func<HttpClient, HttpClient> configure)
        {
            var client = new HttpClient
            {
                Timeout = _requestTimeout
            };

            return configure(client);
        }
    }
}
