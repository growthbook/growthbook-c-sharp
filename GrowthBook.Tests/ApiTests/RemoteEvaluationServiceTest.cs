using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook;
using GrowthBook.Api;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace GrowthBook.Tests.ApiTests
{
    public class RemoteEvaluationServiceTests
    {
        [Fact]
        public async Task EvaluateAsync_ShouldWork()
        {
            var logger = Substitute.For<ILogger<RemoteEvaluationService>>();
            var httpClientFactory = Substitute.For<IHttpClientFactory>();
            var service = new RemoteEvaluationService(logger, httpClientFactory);

        
            var features = new Dictionary<string, Feature>
            {
                { "test", new Feature { DefaultValue = true } }
            };

            var apiResponse = new RemoteEvaluationResponse
            {
                Features = features,
                DateUpdated = DateTimeOffset.UtcNow
            };

            var responseJson = JsonConvert.SerializeObject(apiResponse);

            var httpClient = CreateHttpClientWithResponse(HttpStatusCode.OK, responseJson);
            httpClientFactory.CreateClient(Arg.Is(ConfiguredClients.DefaultApiClient)).Returns(httpClient);

            var request = new RemoteEvaluationRequest
            {
                Attributes = new JObject { ["id"] = "user_123" },
                 Url = "https://api.example.com"
            };
            var result = await service.EvaluateAsync("https://api.example.com", "clientKey", request);

            result.IsSuccess.Should().BeTrue();
            result.Features.Should().ContainKey("test");
        }

        [Fact]
        public async Task EvaluateAsync_ShouldKeepTimestampsInTheResponseAsText()
        {
            const string responseJson = @"{
                ""features"": { ""bandit-feature"": { ""defaultValue"": ""default"", ""rules"": [ {
                    ""key"": ""bandit-exp"", ""seed"": ""bandit-exp"", ""hashAttribute"": ""id"", ""hashVersion"": 2,
                    ""coverage"": 1, ""contextualVariations"": [ ""control"", ""treatment"" ],
                    ""weights"": [ 0.5, 0.5 ], ""meta"": [ { ""key"": ""0"" }, { ""key"": ""1"" } ],
                    ""contextualBanditRef"": ""cb-bandit"" } ] },
                    ""launch-date"": { ""defaultValue"": ""2026-10-20T00:00:00.000Z"" } },
                ""contextualBandits"": { ""cb-bandit"": { ""banditVersion"": 7, ""contexts"": [
                    { ""leafId"": 1, ""condition"": { ""signedUpAt"": ""2026-10-20T00:00:00.000Z"" }, ""weights"": [ 0, 1 ] },
                    { ""leafId"": 2, ""condition"": {}, ""weights"": [ 1, 0 ] } ] } },
                ""dateUpdated"": ""2026-12-01T10:00:00Z""
            }";

            var httpClientFactory = Substitute.For<IHttpClientFactory>();
            httpClientFactory.CreateClient(Arg.Is(ConfiguredClients.DefaultApiClient)).Returns(CreateHttpClientWithResponse(HttpStatusCode.OK, responseJson));
            var service = new RemoteEvaluationService(Substitute.For<ILogger<RemoteEvaluationService>>(), httpClientFactory);

            var result = await service.EvaluateAsync("https://api.example.com", "clientKey", new RemoteEvaluationRequest());

            result.DateUpdated.Should().Be(DateTimeOffset.Parse("2026-12-01T10:00:00Z"));
            result.ContextualBandits["cb-bandit"].Contexts[0].Condition["signedUpAt"].Type.Should().Be(JTokenType.String);
            result.Features["launch-date"].DefaultValue.Type.Should().Be(JTokenType.String);
            result.Features["launch-date"].DefaultValue.ToString().Should().Be("2026-10-20T00:00:00.000Z");

            using var growthBook = new global::GrowthBook.GrowthBook(new Context
            {
                Attributes = new JObject { ["id"] = "1", ["signedUpAt"] = "2026-10-20T00:00:00Z" },
                Features = result.Features,
                ContextualBandits = result.ContextualBandits,
                LoggerFactory = NullLoggerFactory.Instance
            });

            growthBook.EvalFeature("bandit-feature").ExperimentResult.LeafId.Should().Be(2,
                "the leaf asks for that exact text, as it would when polling, not for the same instant written differently");
        }

        [Fact]
        public async Task EvaluateAsync_ShouldKeepTheFeaturesWhenABanditDefinitionDoesNotFit()
        {
            const string responseJson = @"{
                ""features"": { ""flag"": { ""defaultValue"": true } },
                ""contextualBandits"": {
                    ""cb-bandit"": { ""banditVersion"": 7, ""contexts"": [ { ""leafId"": 1, ""condition"": {}, ""weights"": [ 1, 0 ] } ] },
                    ""cb-misfit"": { ""contexts"": [ { ""leafId"": 1, ""condition"": {}, ""weights"": [ 0.5, null ] } ] } }
            }";

            var httpClientFactory = Substitute.For<IHttpClientFactory>();
            httpClientFactory.CreateClient(Arg.Is(ConfiguredClients.DefaultApiClient)).Returns(CreateHttpClientWithResponse(HttpStatusCode.OK, responseJson));
            var service = new RemoteEvaluationService(Substitute.For<ILogger<RemoteEvaluationService>>(), httpClientFactory);

            var result = await service.EvaluateAsync("https://api.example.com", "clientKey", new RemoteEvaluationRequest());

            result.IsSuccess.Should().BeTrue();
            result.Features.Should().ContainKey("flag");
            result.ContextualBandits.Keys.Should().Equal("cb-bandit");
        }

        [Fact]
        public void GetRemoteEvaluationUrl_ShouldGenerateCorrectUrl()
        {
            var logger = Substitute.For<ILogger<RemoteEvaluationService>>();
            var httpClientFactory = Substitute.For<IHttpClientFactory>();
            var service = new RemoteEvaluationService(logger, httpClientFactory);

            var result = service.GetRemoteEvaluationUrl("https://api.example.com/", "clientKey");
            result.Should().Be("https://api.example.com/api/eval/clientKey");
        }

        [Fact]
        public void ValidateRemoteEvaluationConfiguration_ShouldValidate()
        {
            var service = new RemoteEvaluationService(Substitute.For<ILogger<RemoteEvaluationService>>(), Substitute.For<IHttpClientFactory>());

            // Valid config should not throw
            var validContext = new Context { RemoteEval = true, ClientKey = "key", ApiHost = "https://api.example.com" };
            service.ValidateRemoteEvaluationConfiguration(validContext);

            // Invalid config should throw
            var invalidContext = new Context { RemoteEval = true, ClientKey = "key", DecryptionKey = "key", ApiHost = "https://api.example.com" };
            Assert.Throws<ArgumentException>(() => service.ValidateRemoteEvaluationConfiguration(invalidContext));
        }

        private HttpClient CreateHttpClientWithResponse(HttpStatusCode statusCode, string content)
        {
            var handler = new TestHttpMessageHandler((request, cancellationToken) =>
            {
                return Task.FromResult(new HttpResponseMessage(statusCode)
                {
                    Content = new StringContent(content, Encoding.UTF8, "application/json")
                });
            });
            return new HttpClient(handler);
        }

        private class TestHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, System.Threading.CancellationToken, Task<HttpResponseMessage>> _handler;

            public TestHttpMessageHandler(Func<HttpRequestMessage, System.Threading.CancellationToken, Task<HttpResponseMessage>> handler)
            {
                _handler = handler;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
            {
                return _handler(request, cancellationToken);
            }
        }
    }
}
