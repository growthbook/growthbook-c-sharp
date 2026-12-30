using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Api;
using GrowthBook.Api.Extensions;
using GrowthBook.Utilities;
using Newtonsoft.Json;
using Xunit;

namespace GrowthBook.Tests.ApiTests;

public class FileBasedFeatureCacheTests : IDisposable
{
    private const string FirstFeatureId = nameof(FirstFeatureId);
    private const string SecondFeatureId = nameof(SecondFeatureId);

    private readonly string _testCachePath;
    private readonly FileBasedFeatureCache _cache;
    private readonly Feature _firstFeature;
    private readonly Feature _secondFeature;
    private readonly Dictionary<string, Feature> _availableFeatures;

    public FileBasedFeatureCacheTests()
    {
        _testCachePath = Path.Combine(Path.GetTempPath(), $"gb-test-{Guid.NewGuid():N}");

        _cache = new FileBasedFeatureCache("client-under-test", cacheExpirationInSeconds: 60, cachePath: _testCachePath);

        _firstFeature = new() { DefaultValue = 1 };
        _secondFeature = new() { DefaultValue = 2 };
        _availableFeatures = new()
        {
            [FirstFeatureId] = _firstFeature,
            [SecondFeatureId] = _secondFeature
        };
    }

    [Fact]
    public void CacheIsImmediatelyExpiredUponCreation()
    {
        _cache.IsCacheExpired.Should().BeTrue("because no attempt to refresh the cache with features has been made");
    }

    [Fact]
    public async Task FeatureCountAccuratelyReflectsCachedFeatures()
    {
        _cache.FeatureCount.Should().Be(0, "because no features have been cached yet");

        await _cache.RefreshWith(_availableFeatures);

        _cache.FeatureCount.Should().Be(_availableFeatures.Count, "because that's the number of features that were cached");
    }

    [Fact]
    public async Task CacheExpirationStatusWillChangeWhenCacheIsRefreshed()
    {
        _cache.IsCacheExpired.Should().BeTrue("because no attempt to refresh the cache with features has been made");

        await _cache.RefreshWith(_availableFeatures);

        _cache.IsCacheExpired.Should().BeFalse("because the expiration date shifts forward when the cache is refreshed");
    }

    [Fact]
    public async Task GetFeaturesWillRetrieveCopyOfCache()
    {
        await _cache.RefreshWith(_availableFeatures);

        var features = await _cache.GetFeatures();

        features.Should().NotBeNullOrEmpty("because at least one feature has been cached");
        features.Should().NotBeSameAs(_availableFeatures, "because a copy of the cache will be returned to discourage external cache manipulation");
        features.Should().BeEquivalentTo(_availableFeatures, "because all cached features will be present");
    }

    [Fact]
    public async Task FeaturesArePersistedToDiskAfterRefresh()
    {
        await _cache.RefreshWith(_availableFeatures);

        var secondCache = new FileBasedFeatureCache("client-under-test", cacheExpirationInSeconds: 60, cachePath: _testCachePath);

        var features = await secondCache.GetFeatures();

        features.Should().NotBeEmpty("because features were persisted to disk by the first cache instance");
        features.Should().ContainKey(FirstFeatureId);
        features.Should().ContainKey(SecondFeatureId);
    }

    [Fact]
    public async Task ClearCacheRemovesBothMemoryAndFileData()
    {
        await _cache.RefreshWith(_availableFeatures);

        _cache.ClearCache();

        _cache.FeatureCount.Should().Be(0, "because clearing the cache empties the in-memory features");
        _cache.IsCacheExpired.Should().BeTrue("because clearing the cache resets the expiration");

        var secondCache = new FileBasedFeatureCache("client-under-test", cacheExpirationInSeconds: 60, cachePath: _testCachePath);

        var features = await secondCache.GetFeatures();
        features.Should().BeEmpty("because clearing the cache deletes the file from disk");
    }

    [Fact]
    public async Task SetCacheKeyIsolatesCacheByDirectory()
    {
        _cache.SetCacheKey("key-a");
        await _cache.RefreshWith(_availableFeatures);

        var otherCache = new FileBasedFeatureCache("key-b", cacheExpirationInSeconds: 60, cachePath: _testCachePath);

        var features = await otherCache.GetFeatures();
        features.Should().BeEmpty("because a different cache key maps to a different directory");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testCachePath))
            {
                Directory.Delete(_testCachePath, recursive: true);
            }
        }
        catch
        {
            // best effort cleanup
        }
    }

    [Fact]
    public void ACacheKeyIsRequired()
    {
        // Without one every instance sharing a path reads and writes the same file, so one client's
        // features are served to another until its own refresh lands.
        var build = () => new FileBasedFeatureCache(null, cachePath: _testCachePath);

        build.Should().Throw<ArgumentException>().WithMessage("*client key*");

        var buildBlank = () => new FileBasedFeatureCache("   ", cachePath: _testCachePath);

        buildBlank.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task TwoClientsSharingAPathDoNotSeeEachOthersFeatures()
    {
        var first = new FileBasedFeatureCache("client-a", cachePath: _testCachePath);

        await first.RefreshWith(_availableFeatures);

        var second = new FileBasedFeatureCache("client-b", cachePath: _testCachePath);

        (await second.GetFeatures()).Should().BeEmpty(
            "a cache belongs to the client it was keyed for, not to whoever shares the directory");
    }

    [Fact]
    public async Task ChangingTheCacheKeyDropsTheFeaturesOfThePreviousOne()
    {
        _cache.SetCacheKey("client-a");
        await _cache.RefreshWith(_availableFeatures);

        _cache.SetCacheKey("client-b");

        (await _cache.GetFeatures()).Should().BeEmpty(
            "the features held belonged to the previous key, so they cannot answer for this one");
        _cache.FeatureCount.Should().Be(0);
        _cache.IsCacheExpired.Should().BeTrue(
            "and nothing has been cached for this key yet, so a load has to happen");
    }

    [Fact]
    public async Task ChangingTheCacheKeyBackFindsWhatWasStoredForIt()
    {
        _cache.SetCacheKey("client-a");
        await _cache.RefreshWith(_availableFeatures);

        _cache.SetCacheKey("client-b");
        _cache.SetCacheKey("client-a");

        (await _cache.GetFeatures()).Should().ContainKey(FirstFeatureId,
            "coming back to a key reads what was written for it rather than starting empty");
    }

    [Fact]
    public async Task ChangingTheCachePathDropsTheFeaturesFromTheOldOne()
    {
        await _cache.RefreshWith(_availableFeatures);

        var otherPath = Path.Combine(Path.GetTempPath(), $"gb-test-{Guid.NewGuid():N}");

        try
        {
            _cache.SetCustomCachePath(otherPath);

            (await _cache.GetFeatures()).Should().BeEmpty(
                "the features came from the previous directory and say nothing about this one");
        }
        finally
        {
            if (Directory.Exists(otherPath))
            {
                Directory.Delete(otherPath, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AHalfWrittenFileIsNeverLeftBehind()
    {
        await _cache.RefreshWith(_availableFeatures);

        var directory = Directory.GetDirectories(_testCachePath).Single();
        var written = Directory.GetFiles(directory);

        written.Should().ContainSingle("the temporary file is moved into place, not left beside the real one");
        Path.GetFileName(written[0]).Should().Be("gb-features.json");

        // Whatever is on disk has to be a complete document, not a prefix of one.
        var reread = new FileBasedFeatureCache("client-under-test", cachePath: _testCachePath);

        (await reread.GetFeatures()).Should().HaveCount(_availableFeatures.Count);
    }

    [Fact]
    public async Task TheDirectoryNameKeepsTheWholeHash()
    {
        await _cache.RefreshWith(_availableFeatures);

        // Eight hex characters is 32 bits, which is small enough for two client keys to collide and
        // read each other's features - and separating them is the only thing the hash is for.
        var directory = Directory.GetDirectories(_testCachePath).Single();
        var hash = Path.GetFileName(directory).Replace("GrowthBook-Cache-", string.Empty);

        hash.Should().HaveLength(64, "a SHA256 digest in hex, not a prefix of one");
    }

    /// <summary>
    /// The directory name is derived from the client key, so it is predictable. On a shared temporary
    /// directory another local account could create it first and leave a file for this process to load
    /// and evaluate, so the default lives in the user's own tree instead.
    /// </summary>
    [Fact]
    public void TheDefaultBasePathIsInsideTheUsersOwnApplicationData()
    {
        var resolved = FileBasedFeatureCache.ResolveDefaultBasePath("/home/someone/.local/share", logger: null);

        resolved.Should().Be(Path.Combine("/home/someone/.local/share", "GrowthBook"));
        resolved.Should().NotStartWith(Path.GetTempPath(),
            "the temporary directory is shared on most Unix hosts, and another account could create " +
            "the predictable directory first and leave a payload for this process to evaluate");
    }

    /// <summary>
    /// Some hosts report no application data directory at all. The cache still has to work, but the
    /// directory it falls back to may be shared, so the fallback is not silent.
    /// </summary>
    [Fact]
    public void WithNoApplicationDataTheBasePathFallsBackToTemporaryAndSaysSo()
    {
        var logger = new CapturingLogger();

        var resolved = FileBasedFeatureCache.ResolveDefaultBasePath(string.Empty, logger);

        resolved.Should().Be(Path.GetTempPath());
        logger.Messages.Should().Contain(m => m.Contains("falls back to the temporary directory"),
            "a caller whose cache landed somewhere shared has to be able to find that out");
    }

    /// <summary>
    /// And the cache really uses that decision rather than defaulting somewhere of its own. Checked
    /// against whatever this host reports, so the suite does not depend on the host having, or not
    /// having, an application data directory.
    /// </summary>
    [Fact]
    public async Task TheCacheWritesUnderTheResolvedDefaultBasePath()
    {
        // A key no previous run can have used, so a leftover directory cannot answer for the fix.
        var key = $"default-path-{Guid.NewGuid():N}";
        var directoryName = $"GrowthBook-Cache-{Sha256Hex(key)}";

        var expectedBase = FileBasedFeatureCache.ResolveDefaultBasePath(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), logger: null);

        var expected = Path.Combine(expectedBase, directoryName);

        var cache = new FileBasedFeatureCache(key);

        try
        {
            await cache.RefreshWith(_availableFeatures);

            Directory.Exists(expected).Should().BeTrue(
                "the cache writes under the base path the default resolution chose");
        }
        finally
        {
            cache.ClearCache();
        }
    }

    /// <summary>
    /// ISO 8601 strings in a payload stay strings, as they do in the API response. Read back as dates after a
    /// restart, a value that looks like a timestamp would come back with different text.
    /// </summary>
    [Fact]
    public async Task AFeatureReadBackAfterARestartKeepsItsTimestampText()
    {
        const string Launch = "2024-01-01T00:00:00.000Z";

        var features = JsonConvert.DeserializeObject<Dictionary<string, Feature>>(
            @"{ ""launch-date"": { ""defaultValue"": """ + Launch + @""" } }", JsonUtilities.PayloadSettings);

        await _cache.RefreshWith(features);

        var restarted = new FileBasedFeatureCache("client-under-test", cacheExpirationInSeconds: 60, cachePath: _testCachePath);
        var reloaded = await restarted.GetFeatures();

        LaunchDate(features).Should().Be(Launch);
        LaunchDate(reloaded).Should().Be(Launch, "the features read back after a restart have to answer as the API's did");
    }

    private static string LaunchDate(IDictionary<string, Feature> features)
    {
        using var growthBook = new GrowthBook(new Context { Features = features });

        return growthBook.GetFeatureValue("launch-date", "");
    }

    /// <summary>
    /// The SDK never read CachePath, but callers set it, so it stays as an obsolete no-op rather than a compile error.
    /// </summary>
    [Fact]
    public void TheDeprecatedCachePathStillCompilesAndIsCopied()
    {
#pragma warning disable CS0618
        var context = new Context { CachePath = _testCachePath };

        context.Clone().CachePath.Should().Be(_testCachePath);
#pragma warning restore CS0618
    }

    /// <summary>
    /// The temporary file has a random name and is created exclusively. A predictable one in a shared directory could
    /// already be a link another account planted, and writing through it overwrote the file it pointed at.
    /// </summary>
    [SymbolicLinkFact]
    public async Task ALinkPlantedAtTheOldTemporaryNameIsNotWrittenThrough()
    {
        var directory = Path.Combine(_testCachePath, $"GrowthBook-Cache-{Sha256Hex("client-under-test")}");
        Directory.CreateDirectory(directory);

        var victim = Path.Combine(_testCachePath, "victim.txt");
        File.WriteAllText(victim, "untouched");
        File.CreateSymbolicLink(Path.Combine(directory, "gb-features.json.tmp"), victim);

        await _cache.RefreshWith(_availableFeatures);

        File.ReadAllText(victim).Should().Be("untouched", "the cache must not write through a link it did not create");
        (await new FileBasedFeatureCache("client-under-test", cachePath: _testCachePath).GetFeatures()).Should().HaveCount(_availableFeatures.Count);
        Directory.GetFiles(directory, "*.tmp").Should().ContainSingle("only the planted link is left, no temporary file of the cache's own");
    }

    private const string EncryptionKey = "Zvwv/+uhpFDznZ6SX28Yjg==";

    private string CacheFile => Path.Combine(_testCachePath, $"GrowthBook-Cache-{Sha256Hex("client-under-test")}", "gb-features.json");

    private FileBasedFeatureCache AttachedToAClientWith(string decryptionKey, CapturingLogger logger = null)
    {
        var cache = new FileBasedFeatureCache("client-under-test", cachePath: _testCachePath, logger: logger);

        using var growthBook = new GrowthBook(new Context { ClientKey = "client-under-test", DecryptionKey = decryptionKey, FeatureCache = cache });

        return cache;
    }

    [Fact]
    public async Task WithADecryptionKeyTheFileIsEncryptedAndReadBackAfterARestart()
    {
        await AttachedToAClientWith(EncryptionKey).RefreshWith(_availableFeatures);

        File.ReadAllText(CacheFile).Should().NotContain("{").And.NotContain(FirstFeatureId);
        (await AttachedToAClientWith(EncryptionKey).GetFeatures()).Should().BeEquivalentTo(_availableFeatures);
    }

    [Fact]
    public async Task APlainTextFileIsEncryptedOnceTheKeyIsKnown()
    {
        await _cache.RefreshWith(_availableFeatures);
        File.ReadAllText(CacheFile).Should().Contain(FirstFeatureId, "there is no key yet");

        var cache = AttachedToAClientWith(EncryptionKey);

        File.ReadAllText(CacheFile).Should().NotContain(FirstFeatureId);
        (await cache.GetFeatures()).Should().HaveCount(_availableFeatures.Count);
    }

    [Fact]
    public async Task APlainTextFileAtANewLocationIsEncryptedToo()
    {
        await _cache.RefreshWith(_availableFeatures);
        var cache = AttachedToAClientWith(EncryptionKey);
        cache.SetCacheKey("another-client");

        File.WriteAllText(CacheFile, JsonConvert.SerializeObject(_availableFeatures));
        cache.SetCacheKey("client-under-test");

        cache.FeatureCount.Should().Be(_availableFeatures.Count);
        File.ReadAllText(CacheFile).Should().NotContain(FirstFeatureId);
    }

    [Theory]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAA==")]
    [InlineData(null)]
    public async Task AnEncryptedFileIsNotReadWithoutItsKey(string key)
    {
        await AttachedToAClientWith(EncryptionKey).RefreshWith(_availableFeatures);

        AttachedToAClientWith(key).FeatureCount.Should().Be(0);
    }

    [Fact]
    public async Task AFailureToReadTheFileDoesNotLogItsContent()
    {
        await AttachedToAClientWith(EncryptionKey).RefreshWith(_availableFeatures);
        File.WriteAllText(CacheFile, CryptographyUtilities.Encrypt(@"{ ""secret-flag"": { ""rules"": 5 } }", EncryptionKey));

        var logger = new CapturingLogger();
        AttachedToAClientWith(EncryptionKey, logger).FeatureCount.Should().Be(0);

        logger.Messages.Should().Contain(x => x.StartsWith("Failed to load"));
        string.Join("\n", logger.Messages).Should().NotContain("secret-flag");
    }

    private const string BanditFile = @"{
        ""version"": 1,
        ""features"": { ""bandit-feature"": { ""defaultValue"": ""default"", ""rules"": [ {
            ""key"": ""bandit-exp"", ""hashAttribute"": ""id"", ""coverage"": 1, ""weights"": [ 0, 1 ],
            ""contextualBanditRef"": ""cb-bandit"", ""contextualVariations"": [ ""control"", ""treatment"" ] } ] } },
        ""contextualBandits"": { ""cb-bandit"": { ""banditVersion"": 7, ""contexts"": [
            { ""leafId"": 3, ""condition"": { ""since"": ""2024-01-01T00:00:00.000Z"" }, ""weights"": [ 1, 0 ] } ] } },
        ""interleavings"": { ""search"": { ""trackingKey"": ""search-tk"", ""hashAttribute"": ""id"", ""seed"": ""s"",
            ""variations"": [ { ""key"": ""a"", ""config"": { ""since"": ""2024-01-01T00:00:00.000Z"" } }, { ""key"": ""b"" } ] } } }";

    private static FeaturePayload BanditPayload()
    {
        var json = JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JObject>(BanditFile, JsonUtilities.PayloadSettings);

        return new FeaturePayload(
            json["features"].ToObject<Dictionary<string, Feature>>(),
            json["contextualBandits"].ToObject<Dictionary<string, ContextualBanditDefinition>>(),
            json["interleavings"].ToObject<Dictionary<string, InterleavingDefinition>>());
    }

    /// <summary>
    /// Without its definition a bandit rule falls back to its own weights, so a restart would move users to another
    /// variation until the first refresh.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(EncryptionKey)]
    public async Task ContextualBanditsAreReadBackAfterARestart(string decryptionKey)
    {
        await AttachedToAClientWith(decryptionKey).RefreshWith(BanditPayload());

        var payload = await AttachedToAClientWith(decryptionKey).GetPayload();
        using var growthBook = new GrowthBook(new Context
        {
            Attributes = JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JObject>(@"{ ""id"": ""1"", ""since"": ""2024-01-01T00:00:00.000Z"" }", JsonUtilities.PayloadSettings),
            Features = payload.Features,
            ContextualBandits = payload.ContextualBandits
        });
        var result = growthBook.EvalFeature("bandit-feature").ExperimentResult;

        result.VariationId.Should().Be(0);
        result.LeafId.Should().Be(3);
        result.BanditVersion.Should().Be(7);
        JsonConvert.SerializeObject(payload.Interleavings).Should().Be(JsonConvert.SerializeObject(BanditPayload().Interleavings));
        File.ReadAllText(CacheFile).Contains("cb-bandit").Should().Be(decryptionKey is null);
    }

    [Fact]
    public async Task ContextualBanditsAreDroppedWithTheFeaturesTheyBelongTo()
    {
        await _cache.RefreshWith(BanditPayload());
        await _cache.RefreshWith(_availableFeatures);
        (await _cache.GetPayload()).Should().Match<FeaturePayload>(x => x.ContextualBandits == null && x.Interleavings == null);
        (await new FileBasedFeatureCache("client-under-test", cachePath: _testCachePath).GetPayload()).Should().Match<FeaturePayload>(x => x.ContextualBandits == null && x.Interleavings == null);

        await _cache.RefreshWith(BanditPayload());
        _cache.SetCacheKey("another-client");
        (await _cache.GetPayload()).Should().Match<FeaturePayload>(x => x.ContextualBandits == null && x.Interleavings == null);

        await _cache.RefreshWith(BanditPayload());
        _cache.ClearCache();
        (await _cache.GetPayload()).Should().Match<FeaturePayload>(x => x.ContextualBandits == null && x.Interleavings == null);
    }

    /// <summary>
    /// Files written before contextual bandits hold the features alone. Any feature id is possible in them, including
    /// the names the current format uses.
    /// </summary>
    [Theory]
    [InlineData("flag")]
    [InlineData("version")]
    [InlineData("features")]
    [InlineData("contextualBandits")]
    [InlineData("interleavings")]
    public async Task AFileFromBeforeContextualBanditsIsStillRead(string featureId)
    {
        await _cache.RefreshWith(_availableFeatures);
        File.WriteAllText(CacheFile, $@"{{ ""{featureId}"": {{ ""defaultValue"": 1 }} }}");

        var payload = await new FileBasedFeatureCache("client-under-test", cachePath: _testCachePath).GetPayload();

        payload.Features.Should().ContainSingle().Which.Key.Should().Be(featureId);
        payload.ContextualBandits.Should().BeNull();
        payload.Interleavings.Should().BeNull();
    }

    [Theory]
    [InlineData(@"{ ""version"": 2, ""features"": { ""flag"": { ""defaultValue"": 1 } } }")]
    [InlineData(@"{ ""version"": 1 }")]
    [InlineData(@"{ ""version"": 1, ""features"": null }")]
    [InlineData(@"{")]
    [InlineData("")]
    public async Task AFileItCannotReadLeavesTheCacheEmpty(string content)
    {
        await _cache.RefreshWith(BanditPayload());
        File.WriteAllText(CacheFile, content);

        var payload = await new FileBasedFeatureCache("client-under-test", cachePath: _testCachePath).GetPayload();

        payload.Features.Should().BeEmpty();
        payload.ContextualBandits.Should().BeNull();
        payload.Interleavings.Should().BeNull();
    }

    [Fact]
    public async Task ADefinitionItCannotReadCostsNeitherTheFeaturesNorItsPrivacy()
    {
        await _cache.RefreshWith(BanditPayload());
        File.WriteAllText(CacheFile, BanditFile.Replace(@"""banditVersion"": 7", @"""banditVersion"": ""synthetic-secret""").Replace(@"""config"": {", @"""key"": {"));

        var logger = new CapturingLogger();
        var payload = await new FileBasedFeatureCache("client-under-test", cachePath: _testCachePath, logger: logger).GetPayload();

        payload.Features.Should().ContainKey("bandit-feature");
        payload.ContextualBandits.Should().BeEmpty();
        payload.Interleavings.Should().BeEmpty();
        logger.Messages.Should().Contain(x => x.Contains("cb-bandit"));
        string.Join("\n", logger.Messages).Should().NotContain("synthetic-secret");

        var withoutALogger = new FileBasedFeatureCache("client-under-test", cachePath: _testCachePath);
        withoutALogger.FeatureCount.Should().Be(1, "the default logger is none at all");
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<FileBasedFeatureCache>
    {
        public List<string> Messages { get; } = new List<string>();

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter)
        {
            lock (Messages)
            {
                Messages.Add(formatter(state, exception) + exception);
            }
        }
    }

    private static string Sha256Hex(string input)
    {
        using var sha256 = System.Security.Cryptography.SHA256.Create();

        var hash = sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(input));

        return BitConverter.ToString(hash).Replace("-", string.Empty).ToLowerInvariant();
    }
}

/// <summary>
/// Changes the process-wide Json.NET defaults, so it runs with no other test beside it.
/// </summary>
[CollectionDefinition(nameof(FileBasedFeatureCacheJsonDefaultsTests), DisableParallelization = true)]
[Collection(nameof(FileBasedFeatureCacheJsonDefaultsTests))]
public class FileBasedFeatureCacheJsonDefaultsTests
{
    [Fact]
    public async Task TheFileKeepsItsIdsWhateverTheApplicationsJsonDefaultsAre()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gb-test-{Guid.NewGuid():N}");
        var defaults = JsonConvert.DefaultSettings;

        try
        {
            JsonConvert.DefaultSettings = () => new JsonSerializerSettings { ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver() };

            await new FileBasedFeatureCache("client-under-test", cachePath: path).RefreshWith(new FeaturePayload(
                new Dictionary<string, Feature> { ["Flag_One"] = new Feature { DefaultValue = 1 } },
                new Dictionary<string, ContextualBanditDefinition> { ["CB_One"] = new ContextualBanditDefinition { BanditVersion = 7 } }));

            var payload = await new FileBasedFeatureCache("client-under-test", cachePath: path).GetPayload();

            payload.Features.Keys.Should().Equal("Flag_One");
            payload.ContextualBandits.Keys.Should().Equal("CB_One");
        }
        finally
        {
            JsonConvert.DefaultSettings = defaults;
            Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public void TheSectionsOfAnApiPayloadAreFoundWhateverTheApplicationsJsonDefaultsAre()
    {
        var options = new GrowthBookConfigurationOptions { DecryptionKey = "Zvwv/+uhpFDznZ6SX28Yjg==" };
        var features = CryptographyUtilities.Encrypt(@"{ ""flag"": {} }", options.DecryptionKey);
        var interleavings = CryptographyUtilities.Encrypt(@"{ ""search"": { ""seed"": ""s"" } }", options.DecryptionKey);
        var defaults = JsonConvert.DefaultSettings;

        try
        {
            JsonConvert.DefaultSettings = () => new JsonSerializerSettings { ContractResolver = new Newtonsoft.Json.Serialization.DefaultContractResolver { NamingStrategy = new Newtonsoft.Json.Serialization.SnakeCaseNamingStrategy() } };

            var payload = HttpClientExtensions.ParsePayloadFrom(
                $@"{{ ""encryptedFeatures"": ""{features}"", ""contextualBandits"": {{ ""cb"": {{ ""banditVersion"": 7 }} }}, ""encryptedInterleavings"": ""{interleavings}"" }}",
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                options);

            payload.Features.Keys.Should().Equal("flag");
            payload.ContextualBandits["cb"].BanditVersion.Should().Be(7);
            payload.Interleavings["search"].Seed.Should().Be("s");
        }
        finally
        {
            JsonConvert.DefaultSettings = defaults;
        }
    }
}

/// <summary>
/// A test that plants a symbolic link. Windows allows creating one only with Developer Mode or the right privilege, so
/// where it is not allowed the test is reported as skipped instead of failing for a reason unrelated to the cache.
/// </summary>
internal sealed class SymbolicLinkFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> Supported = new Lazy<bool>(CanCreateSymbolicLinks);

    public SymbolicLinkFactAttribute()
    {
        if (!Supported.Value)
        {
            Skip = "This host does not allow creating symbolic links.";
        }
    }

    private static bool CanCreateSymbolicLinks()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"gb-link-probe-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, "target");
            File.WriteAllText(target, string.Empty);
            File.CreateSymbolicLink(Path.Combine(directory, "link"), target);

            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException || ex is PlatformNotSupportedException)
        {
            return false;
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // A probe left behind in the temporary directory is harmless.
            }
        }
    }
}
