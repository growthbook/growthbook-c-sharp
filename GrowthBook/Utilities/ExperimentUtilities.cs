using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using GrowthBook.Extensions;
using GrowthBook.Services;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GrowthBook.Utilities
{
    internal static class ExperimentUtilities
    {
        /// <summary>
        /// Checks if an experiment variation is being forced via a URL query string.
        /// </summary>
        /// <param name="id">The id field to search for in the query string.</param>
        /// <param name="url">The url to search.</param>
        /// <param name="numVariations">The number of variations in the experiment.</param>
        /// <returns>The overridden variation id, or null if not found.</returns>
        public static int? GetQueryStringOverride(string id, string url, int numVariations)
        {
            if (url.IsNullOrWhitespace())
            {
                return null;
            }

            // Read the text after the first '?' instead of parsing the URL, so a malformed or relative
            // URL doesn't throw and gives the same override as the JavaScript SDK.
            var parts = url.Split('?');
            var query = parts.Length > 1 ? parts[1].Split('#')[0] : null;

            if (query.IsNullOrWhitespace())
            {
                return null;
            }

            NameValueCollection qs = HttpUtility.ParseQueryString(query);
            var variation = qs.Get(id);

            if (variation.IsNullOrWhitespace())
            {
                return null;
            }

            if (!int.TryParse(variation, out var varId))
            {
                return null;
            }

            if (varId < 0 || varId >= numVariations)
            {
                return null;
            }

            return varId;
        }

        /// <summary>
        /// Checks if a userId is within an experiment namespace or not.
        /// </summary>
        /// <param name="userId">The user id string to check.</param>
        /// <param name="nSpace">The namespace to check.</param>
        /// <returns>True if the userid is within the experiment namespace.</returns>
        public static bool InNamespace(string userId, Namespace nSpace)
        {
            var n = HashUtilities.Hash("__" + nSpace.Id, userId, 1);
            return n >= nSpace.Start && n < nSpace.End;
        }

        /// <summary>
        /// Returns an array of doubles with numVariations items that are all equal and sum to 1.
        /// </summary>
        /// <param name="numVariations">The number of variations to generate weights for.</param>
        /// <returns>Array of doubles with numVariations items that are all equal and sum to 1.</returns>
        public static IEnumerable<double> GetEqualWeights(int numVariations)
        {
            if (numVariations >= 1)
            {
                for (int i = 0; i < numVariations; i++)
                {
                    yield return 1.0 / numVariations;
                }
            }
        }

        /// <summary>
        /// Converts an experiment's coverage and variation weights into an list of bucket ranges.
        /// </summary>
        /// <param name="numVariations">The number of variations to convert.</param>
        /// <param name="coverage">The experiment's coverage (defaults to 1).</param>
        /// <param name="weights">Optional list of variant weights.</param>
        /// <returns>A list of bucket ranges.</returns>
        public static IEnumerable<BucketRange> GetBucketRanges(int numVariations, double coverage = 1.0, IEnumerable<double> weights = null)
        {
            if (coverage < 0)
            {
                coverage = 0;
            }
            else if (coverage > 1)
            {
                coverage = 1;
            }

            var allWeights = weights?.ToArray();

            if (allWeights == null || allWeights.Length != numVariations)
            {
                allWeights = GetEqualWeights(numVariations).ToArray();
            }

            double totalWeight = allWeights.Sum();

            if (totalWeight < 0.99 || totalWeight > 1.01)
            {
                allWeights = GetEqualWeights(numVariations).ToArray();
            }

            var cumulative = 0d;

            for (int i = 0; i < allWeights.Length; i++)
            {
                var start = cumulative;
                cumulative += allWeights[i];
                yield return new BucketRange(start, (start + coverage * allWeights[i]));
            }
        }

        /// <summary>
        /// Given a hash and bucket ranges, assign one of the bucket ranges.
        /// </summary>
        /// <param name="n">The hash value.</param>
        /// <param name="ranges">LIst of bucket ranges to compare the hash to.</param>
        /// <returns>The selected variation id, or -1 if no match is found.</returns>
        public static int ChooseVariation(double n, IList<BucketRange> ranges)
        {
            for (int i = 0; i < ranges.Count; i++)
            {
                if (InRange(n, ranges[i]))
                {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>
        /// Determine whether the given number falls within the provided bucket range.
        /// </summary>
        /// <param name="number">The number to verify.</param>
        /// <param name="range">The bucket range.</param>
        /// <returns>True if the value is in the range, false otherwise.</returns>
        public static bool InRange(double number, BucketRange range) => number >= range.Start && number < range.End;

        public static bool IsUrlTargeted(string url, IEnumerable<UrlPattern> urlPatterns)
        {
            var allPatterns = urlPatterns.ToArray();

            if (!allPatterns.Any())
            {
                return false;
            }

            var hasIncludeRules = false;
            var isIncluded = false;

            foreach (var pattern in allPatterns)
            {
                var isMatch = EvaluateUrlTarget(url, pattern);

                if (!pattern.Include)
                {
                    if (isMatch)
                    {
                        return false;
                    }
                }
                else
                {
                    hasIncludeRules = true;

                    if (isMatch)
                    {
                        return isIncluded;
                    }
                }
            }

            return isIncluded || !hasIncludeRules;
        }

        private static bool EvaluateUrlTarget(string url, UrlPattern pattern)
        {
            var parsed = new Uri(url);

            if (pattern.Type == "regex")
            {
                var regex = GetUrlRegex(pattern);

                if (regex is null)
                {
                    return false;
                }

                return
                    regex.IsMatch(parsed.AbsolutePath) ||
                    regex.IsMatch(parsed.AbsolutePath.Substring(parsed.Host.Length));
            }
            else if (pattern.Type == "simple")
            {
                return EvaluateSimpleUrlTarget(parsed, pattern);
            }

            return false;
        }

        private static bool EvaluateSimpleUrlTarget(Uri actual, UrlPattern pattern)
        {
            // If a protocol is missing, but a host is specified, add `https://` to the front
            // Use "_____" as the wildcard since `*` is not a valid hostname in some browsers

            var currentPattern = pattern.Pattern;

            var match = Regex.Match(currentPattern, "^([^:/?]*)\\.");

            if (match.Success)
            {
                currentPattern = $"https://{currentPattern}";
            }

            var expected = currentPattern.Replace("*", "_____");
            var expectedUri = new Uri($"https://{expected}");

            // Compare each part of the URL separately

            var comparisons = new List<(string Actual, string Expected, bool IsPath)>
            {
                (actual.Host, expectedUri.Host, false),
                (actual.AbsolutePath, expectedUri.AbsolutePath, true)
            };

            // We only want to compare hashes if it's explicitly being targeted

            if (expectedUri.ContainsHashInPath())
            {
                comparisons.Add((actual.GetHashContents(), expectedUri.GetHashContents(), false));
            }

            var actualQueryParameters = HttpUtility.ParseQueryString(actual.Query);
            var expectedQueryParameters = HttpUtility.ParseQueryString(expectedUri.Query);

            for(var i = 0; i < expectedQueryParameters.Count; i++)
            {
                comparisons.Add((actualQueryParameters[i] ?? string.Empty, expectedQueryParameters[i], false));
            }

            // Any failure means the whole thing fails.

            return comparisons.Any(x => !EvaluateSimpleUrlPart(x.Actual, x.Expected, x.IsPath));
        }

        private static bool EvaluateSimpleUrlPart(string actual, string expected, bool isPath)
        {
            var escaped = Regex.Replace(expected, @"[*.+?^${}()|[\]\\]", @"\$&");
            var escapedWithWildcards = escaped.Replace("_____", ".*");

            if (isPath)
            {
                // When matching path name, make leading/trailing slashes optional

                escapedWithWildcards = Regex.Replace(escapedWithWildcards, @"(^\/|\/$)", string.Empty);
                escapedWithWildcards = $@"\/?{escapedWithWildcards}\/?";
            }

            var regex = new Regex($"^{escapedWithWildcards}$");

            return regex.IsMatch(actual);
        }

        private static Regex GetUrlRegex(UrlPattern pattern)
        {
            try
            {
                var match = Regex.IsMatch(pattern.Pattern, @"([^\\])\/");
                var escaped = Regex.Replace(pattern.Pattern, @"([^\\])\/", @"$1\/");

                return new Regex(escaped);
            }
            catch
            {
                return default;
            }
        }

        /// <summary>
        /// Builds the user's sticky document with the new assignments added to what the service and the
        /// in-memory documents already hold, the in-memory ones taking precedence as in the JS SDK.
        /// </summary>
        public static (StickyAssignmentsDocument Document, bool IsChanged) GenerateStickyBucketAssignment(IStickyBucketService stickyBucketService, IDictionary<string, StickyAssignmentsDocument> cachedDocuments, string attributeName, string attributeValue, IDictionary<string, string> assignments)
        {
            var document = new StickyAssignmentsDocument(attributeName, attributeValue);
            var stored = stickyBucketService?.GetAssignments(attributeName, attributeValue);
            StickyAssignmentsDocument cached = null;

            cachedDocuments?.TryGetValue(document.FormattedAttribute, out cached);

            var newAssignments = new Dictionary<string, string>(stored?.Assignments ?? new Dictionary<string, string>());

            newAssignments.MergeWith(new[] { cached?.Assignments ?? new Dictionary<string, string>(), assignments });

            var isChanged = !HaveSameAssignments(stored?.Assignments, newAssignments) || !HaveSameAssignments(cached?.Assignments, newAssignments);

            return (new StickyAssignmentsDocument(attributeName, attributeValue, newAssignments), isChanged);
        }

        private static bool HaveSameAssignments(IDictionary<string, string> existing, IDictionary<string, string> merged) =>
            existing != null
            && existing.Count == merged.Count
            && merged.All(pair => existing.TryGetValue(pair.Key, out var value) && value == pair.Value);

        public static StickyBucketVariation GetStickyBucketVariation(Experiment experiment, int bucketVersion, int minBucketVersion, IList<VariationMeta> meta, JObject attributes, IDictionary<string, StickyAssignmentsDocument> document)
        {
            var id = GetStickyBucketExperimentKey(experiment.Key, experiment.BucketVersion);
            var assignments = GetStickyBucketAssignments(attributes, document, experiment.HashAttribute, experiment.FallbackAttribute);

            if (experiment.MinBucketVersion > 0)
            {
                for(var i = 0; i < experiment.MinBucketVersion; i++)
                {
                    var blockedKey = GetStickyBucketExperimentKey(experiment.Key, i);

                    if (assignments.ContainsKey(blockedKey))
                    {
                        return new StickyBucketVariation(-1, isVersionBlocked: true);
                    }
                }
            }

            if (!assignments.TryGetValue(id, out var variationKey))
            {
                return new StickyBucketVariation(-1, isVersionBlocked: false);
            }

            var variationIndex = FindVariationIndex(meta, variationKey);
                        
            return new StickyBucketVariation(variationIndex, isVersionBlocked: false);
        }

        private static IDictionary<string, string> GetStickyBucketAssignments(JObject attributes, IDictionary<string, StickyAssignmentsDocument> stickyAssignmentDocs, string hashAttribute, string fallbackAttribute)
        {
            var mergedAssignments = new Dictionary<string, string>();

            if (stickyAssignmentDocs is null)
            {
                return mergedAssignments;
            }

            (var hashAttributeWithoutFallback, var hashValueWithoutFallback) = attributes.GetHashAttributeAndValue(hashAttribute, default);
            var hashKey = new StickyAssignmentsDocument(hashAttributeWithoutFallback, hashValueWithoutFallback);

            (var hashAttributeWithFallback, var hashValueWithFallback) = attributes.GetHashAttributeAndValue(fallbackAttribute, default);
            var fallbackKey = new StickyAssignmentsDocument(hashAttributeWithFallback, hashValueWithFallback);

            var pendingAssignments = new List<IDictionary<string, string>>();

            // We're grabbing any fallback values first so that the original can override them if present as well.

            if (fallbackKey.HasValue && stickyAssignmentDocs.TryGetValue(fallbackKey.FormattedAttribute, out var fallbackDocument))
            {
                pendingAssignments.Add(fallbackDocument.Assignments);
            }

            if (stickyAssignmentDocs.TryGetValue(hashKey.FormattedAttribute, out var document))
            {
                pendingAssignments.Add(document.Assignments);
            }

            return mergedAssignments.MergeWith(pendingAssignments);
        }

        private static int FindVariationIndex(IList<VariationMeta> meta, string key)
        {
            for(var i = 0; i < meta.Count; i++)
            {
                if (meta[i].Key == key)
                {
                    return i;
                }
            }

            return -1;
        }

        public static string GetStickyBucketExperimentKey(string key, int bucketVersion) => $"{KeyAsText(key)}__{bucketVersion}";

        /// <summary>
        /// An experiment key as the JavaScript SDK writes it into a string, where a missing key becomes "undefined".
        /// </summary>
        internal static string KeyAsText(string key) => key ?? "undefined";

        /// <summary>
        /// Whether any of the filters excludes this run.
        /// </summary>
        /// <remarks>
        /// Moved here from <see cref="GrowthBook"/> unchanged, taking the attributes as an argument
        /// rather than reading the instance's own, so that an evaluation can be performed for a set of
        /// attributes the instance does not hold.
        /// </remarks>
        public static bool IsFilteredOut(IEnumerable<Filter> filters, JObject attributes, ILogger logger = null)
        {
            foreach (var filter in filters)
            {
                (_, var hashValue) = attributes.GetHashAttributeAndValue(filter.Attribute);

                if (hashValue is null)
                {
                    logger?.LogDebug("Attributes are missing a filter's hash attribute of '{FilterAttribute}', marking as filtered out", filter.Attribute);
                    return true;
                }

                var bucket = HashUtilities.Hash(filter.Seed, hashValue, filter.HashVersion);

                var isInAnyRange = filter.Ranges.Any(x => InRange(bucket.Value, x));

                if (!isInAnyRange)
                {
                    logger?.LogDebug("This run is not in any range associated with a filter, marking as filtered out");
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Whether this run falls inside the rule's rollout.
        /// </summary>
        /// <remarks>
        /// Moved here from <see cref="GrowthBook"/> unchanged, for the same reason as
        /// <see cref="IsFilteredOut"/>.
        /// </remarks>
        public static bool IsIncludedInRollout(string seed, JObject attributes, string hashAttribute = null, string fallbackAttribute = null, BucketRange range = null, double? coverage = null, int? hashVersion = null, ILogger logger = null)
        {
            if (coverage == null && range == null)
            {
                logger?.LogDebug("No coverage value or range was specified, marking as included in rollout");
                return true;
            }

            if (range is null && coverage == 0)
            {
                logger?.LogDebug("Range and coverage were not set, marking as not included in rollout");
                return false;
            }

            (_, var hashValue) = attributes.GetHashAttributeAndValue(hashAttribute, fallbackAttribute);

            if (hashValue is null)
            {
                logger?.LogDebug("Attributes do not have a value for hash attribute '{HashAttribute}', marking as excluded from rollout", hashAttribute);
                return false;
            }

            var bucket = HashUtilities.Hash(seed, hashValue, hashVersion ?? 1);

            if (range != null)
            {
                return InRange(bucket.Value, range);
            }

            if (coverage != null)
            {
                // Half-open like InRange, so a coverage of k/10000 includes exactly k hash buckets
                return bucket < coverage;
            }

            return true;
        }
    
        /// <summary>
        /// The sticky bucket identifiers that could matter for this payload and this user.
        /// </summary>
        /// <remarks>
        /// Only rules and experiments that assign variations can use sticky bucketing, so only their
        /// hash and fallback attributes are worth loading documents for. Returned in the
        /// <c>name||value</c> form the sticky bucket service keys on, and only for attributes the
        /// user actually has.
        /// </remarks>
        public static IEnumerable<string> DeriveIdentifierAttributes(IDictionary<string, Feature> features, IList<Experiment> experiments, JObject attributes)
        {
            var attributeNames = new HashSet<string>();

            foreach (var feature in features?.Values ?? Enumerable.Empty<Feature>())
            {
                foreach (var rule in feature?.Rules ?? Enumerable.Empty<FeatureRule>())
                {
                    if (rule.Variations.IsNull())
                    {
                        continue;
                    }

                    attributeNames.Add(rule.HashAttribute ?? "id");

                    if (!string.IsNullOrEmpty(rule.FallbackAttribute))
                    {
                        attributeNames.Add(rule.FallbackAttribute);
                    }
                }
            }

            foreach (var experiment in experiments ?? Enumerable.Empty<Experiment>())
            {
                attributeNames.Add(experiment.HashAttribute ?? "id");

                if (!string.IsNullOrEmpty(experiment.FallbackAttribute))
                {
                    attributeNames.Add(experiment.FallbackAttribute);
                }
            }

            return attributeNames
                .Select(name => attributes.GetHashAttributeAndValue(name))
                .Where(pair => pair.Value != null)
                .Select(pair => new StickyAssignmentsDocument(pair.Attribute, pair.Value).FormattedAttribute)
                .Distinct();
        }
}
}
