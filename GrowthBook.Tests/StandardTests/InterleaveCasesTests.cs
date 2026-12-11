using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Api;
using GrowthBook.Api.Extensions;
using GrowthBook.Evaluation;
using GrowthBook.MultiUser;
using GrowthBook.MultiUser.Configuration;
using GrowthBook.Utilities;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace GrowthBook.Tests.StandardTests;

/// <summary>
/// The teamDraft and interleave cases the Go SDK added to its copy of cases.json, generated with the JavaScript SDK.
/// </summary>
public class InterleaveCasesTests
{
    public sealed class CaseRankerConfig
    {
        public string List { get; set; }
    }

    private static JObject Cases { get; } = LoadCases();

    public static IEnumerable<object[]> TeamDraftCases() => Cases["teamDraft"].Select(x => new object[] { (string)x[0] });

    public static IEnumerable<object[]> InterleaveCases() => Cases["interleave"].Select(x => new object[] { (string)x[0] });

    [Theory]
    [MemberData(nameof(TeamDraftCases))]
    public void TeamDraft(string name)
    {
        var testCase = Find("teamDraft", name);
        var lists = new[] { (JArray)testCase[1], (JArray)testCase[2] };
        var firstPickers = testCase[3].ToObject<int[]>();
        var maxItems = testCase[4].Type == JTokenType.Null ? (int?)null : (int)testCase[4];
        var expected = testCase[5];

        var getItemId = Interleaver.DefaultItemId<JToken>();
        var ids = lists.Select(list => list.Select(getItemId).ToArray()).ToArray();

        var picks = Interleaver.TeamDraft(ids, round => firstPickers[round % firstPickers.Length], maxItems);

        var items = new JArray(picks.Select(pick => lists[pick.Ranker][pick.Index]));
        var meta = JArray.FromObject(picks.Select((pick, position) => new InterleavedItem
        {
            ItemId = ids[pick.Ranker][pick.Index],
            Variation = new[] { "A", "B" }[pick.Ranker],
            Position = position,
            Competitive = pick.Competitive
        }));

        AssertJson(items, expected["items"]);
        AssertJson(meta, expected["meta"]);
    }

    [Theory]
    [MemberData(nameof(InterleaveCases))]
    public async Task InterleaveOnAnInstance(string name)
    {
        var testCase = Find("interleave", name);
        var environment = (JObject)testCase[1];
        var exposures = new List<InterleaveExposure>();

        using var growthBook = new GrowthBook(new Context
        {
            Attributes = (JObject)environment["attributes"],
            Enabled = (bool?)environment["enabled"] ?? true,
            QaMode = (bool?)environment["qaMode"] ?? false,
            FeatureRepository = new PayloadRepository(Parse(environment["payload"])),
            InterleaveExposureCallback = exposures.Add,
            LoggerFactory = NullLoggerFactory.Instance
        });

        await growthBook.LoadFeatures();

        await AssertCase(testCase, exposures, options => growthBook.InterleaveAsync(options));
    }

    [Theory]
    [MemberData(nameof(InterleaveCases))]
    public async Task InterleaveOnAMultiUserClient(string name)
    {
        var testCase = Find("interleave", name);
        var environment = (JObject)testCase[1];
        var exposures = new List<InterleaveExposure>();

        using var client = new GrowthBookClient(new Options
        {
            Enabled = (bool?)environment["enabled"] ?? true,
            QaMode = (bool?)environment["qaMode"] ?? false,
            FeatureRepository = new PayloadRepository(Parse(environment["payload"])),
            InterleaveExposureCallback = exposures.Add,
            LoggerFactory = NullLoggerFactory.Instance
        });

        (await client.InitializeAsync()).Success.Should().BeTrue();

        var user = new UserContext { Attributes = (JObject)environment["attributes"] };

        await AssertCase(testCase, exposures, options => client.InterleaveAsync(options, user));
    }

    private static async Task AssertCase(JToken testCase, List<InterleaveExposure> exposures, Func<InterleaveOptions<JToken, CaseRankerConfig>, Task<InterleaveResult<JToken>>> interleave)
    {
        var options = (JObject)testCase[2];
        var expected = (JObject)testCase[3];
        var lists = (JObject)options["lists"];

        var call = interleave(new InterleaveOptions<JToken, CaseRankerConfig>
        {
            Key = (string)options["key"],
            RankingId = (string)options["rankingId"],
            MaxItems = (int?)options["maxItems"],
            Enabled = (bool?)options["enabled"] ?? true,
            FallbackConfig = options["fallbackConfig"].ToObject<CaseRankerConfig>(),
            GetList = (config, cancellationToken) =>
            {
                if (!(lists[config.List] is JArray list))
                {
                    throw new InvalidOperationException($"no list {config.List}");
                }

                return Task.FromResult<IList<JToken>>(list.ToList());
            }
        });

        if ((bool?)expected["error"] == true)
        {
            await call.Awaiting(x => x).Should().ThrowAsync<InvalidOperationException>();
            exposures.Should().BeEmpty();

            return;
        }

        var result = await call;

        AssertJson(new JArray(result.Result), expected["result"]);
        result.InExperiment.Should().Be((bool)expected["inExperiment"]);
        result.Variation.Should().Be((string)expected["variation"]);
        result.RankingId.Should().Be((string)options["rankingId"]);
        AssertJson(JObject.FromObject(result.TrackingProps), expected["trackingProps"]);
        (result.Reason is null).Should().Be(result.InExperiment, "a reason is given exactly when the list was not interleaved");

        if (expected["exposure"].Type == JTokenType.Null)
        {
            exposures.Should().BeEmpty();

            return;
        }

        exposures.Should().ContainSingle();
        exposures[0].Timestamp.Should().BePositive();

        var exposure = JObject.FromObject(exposures[0]);
        exposure.Remove("timestamp");

        AssertJson(exposure, expected["exposure"]);
    }

    private static void AssertJson(JToken actual, JToken expected) =>
        JToken.DeepEquals(actual, expected).Should().BeTrue($"expected {expected.ToString(Newtonsoft.Json.Formatting.None)} but found {actual.ToString(Newtonsoft.Json.Formatting.None)}");

    private static FeaturePayload Parse(JToken payload)
    {
        var parsed = HttpClientExtensions.ParsePayloadFrom(payload.ToString(), NullLogger<FeatureRefreshWorker>.Instance, new GrowthBookConfigurationOptions());

        return new FeaturePayload(parsed.Features, parsed.ContextualBandits, parsed.Interleavings);
    }

    private static JToken Find(string section, string name) => Cases[section].Single(x => (string)x[0] == name);

    private static JObject LoadCases()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("GrowthBook.Tests.Json.interleave-cases.json");
        using var reader = new StreamReader(stream!);

        return JObject.Parse(reader.ReadToEnd());
    }

    /// <summary>
    /// Serves one payload, as a repository that delivers features with the definitions beside them.
    /// </summary>
    internal sealed class PayloadRepository : IGrowthBookFeatureRepository, IGrowthBookContextualBanditSource
    {
        private readonly FeaturePayload _payload;

        public PayloadRepository(FeaturePayload payload) => _payload = payload;

        public Task<FeaturePayload> GetPayload(GrowthBookRetrievalOptions options = null, CancellationToken? cancellationToken = null) => Task.FromResult(_payload);

        public Task<FeaturePayload> GetPayloadWithContext(Context context, GrowthBookRetrievalOptions options = null, CancellationToken? cancellationToken = null) => Task.FromResult(_payload);

        public void Cancel()
        {
        }

        public Task<IDictionary<string, Feature>> GetFeatures(GrowthBookRetrievalOptions options = null, CancellationToken? cancellationToken = null) => Task.FromResult(_payload.Features);

        public Task<IDictionary<string, Feature>> GetFeaturesWithContext(Context context, GrowthBookRetrievalOptions options = null, CancellationToken? cancellationToken = null) => Task.FromResult(_payload.Features);

        public bool HasIdenticalAssignment(string experimentKey, ExperimentAssignment assignment) => false;

        public void RecordAssignment(string experimentKey, ExperimentAssignment assignment)
        {
        }

        public bool IsAlreadyTracked(string trackingKey) => false;

        public void MarkAsTracked(string trackingKey)
        {
        }

        public bool TryMarkAsTracked(string trackingKey) => true;
    }
}
