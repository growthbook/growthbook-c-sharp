using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using GrowthBook.Extensions;
using GrowthBook.Providers;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GrowthBook.Utilities
{
    /// <summary>
    /// What an interleave call reads from the instance it runs on, taken from one payload.
    /// </summary>
    internal sealed class InterleaveEnvironment
    {
        public FeaturePayload Payload { get; set; }

        /// <summary>Evaluates a feature against <see cref="Payload"/> for the user.</summary>
        public Func<string, FeatureResult> EvaluateFeature { get; set; }

        /// <summary>The user's attributes as the evaluation sees them.</summary>
        public Func<JObject> GetAttributes { get; set; }

        public bool ExperimentsDisabled { get; set; }

        public Action<InterleaveExposure> OnExposure { get; set; }

        /// <summary>True the first time an exposure goes unrecorded on this instance.</summary>
        public Func<bool> IsFirstUnrecordedExposure { get; set; }

        public ILogger Logger { get; set; }
    }

    internal static class Interleaver
    {
        internal struct DraftPick
        {
            public DraftPick(int ranker, int index, bool competitive)
            {
                Ranker = ranker;
                Index = index;
                Competitive = competitive;
            }

            public int Ranker { get; }
            public int Index { get; }
            public bool Competitive { get; }
        }

        public static async Task<InterleaveResult<T>> InterleaveAsync<T, TConfig>(InterleaveOptions<T, TConfig> options, InterleaveEnvironment environment, CancellationToken cancellationToken)
        {
            if (options is null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            if (options.GetList is null)
            {
                throw new ArgumentException("Interleave needs GetList", nameof(options));
            }

            if (options.MaxItems < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(options), "MaxItems cannot be negative");
            }

            var getItemId = options.GetItemId ?? DefaultItemId<T>();
            var logger = environment.Logger;
            var rankingId = options.RankingId ?? Guid.NewGuid().ToString();
            var key = options.Key;

            InterleavingDefinition definition = null;
            var hasDefinition = key != null && environment.Payload?.Interleavings != null
                && environment.Payload.Interleavings.TryGetValue(key, out definition) && definition != null;
            var variations = hasDefinition && definition.Variations != null
                ? definition.Variations
                : (IList<InterleavingVariation>)new InterleavingVariation[0];

            InterleaveResult<T> NotInterleaved(string variation, InterleaveReason reason, IList<T> items) => new InterleaveResult<T>
            {
                Result = Cap(items, options.MaxItems),
                Variation = variation,
                Reason = reason,
                RankingId = rankingId
            };

            async Task<InterleaveResult<T>> Serve(int index, InterleaveReason reason)
            {
                var config = options.FallbackConfig;
                string variation = null;

                if (index >= 0)
                {
                    if (TryDecodeConfig(variations[index], out TConfig decoded))
                    {
                        config = decoded;
                        variation = variations[index]?.Key;
                    }
                    else
                    {
                        logger.LogError("Interleave ranker '{Ranker}' of '{InterleavingKey}' has a config that does not decode into {ConfigType}, serving the fallback config", variations[index]?.Key, key, typeof(TConfig).Name);
                        reason = InterleaveReason.InvalidConfig;
                    }
                }

                var items = await FetchList(options.GetList, config, cancellationToken).ConfigureAwait(false);

                return NotInterleaved(variation, reason, items);
            }

            if (!options.Enabled || environment.ExperimentsDisabled)
            {
                return await Serve(variations.Count > 0 ? 0 : -1, InterleaveReason.Disabled).ConfigureAwait(false);
            }

            if (variations.Count != 2)
            {
                return await Serve(-1, InterleaveReason.NoExperiment).ConfigureAwait(false);
            }

            var flag = environment.EvaluateFeature(InterleavingUtilities.FeaturePrefix + key)?.Value;
            var hashValue = HashText(environment.GetAttributes()?[definition.HashAttribute ?? string.Empty]);

            if (!(flag is JObject flagObject) || !IsTruthy(flagObject["interleave"]))
            {
                var reason = hashValue is null ? InterleaveReason.NoHashAttribute : InterleaveReason.NotTargeted;

                if (flag?.Type == JTokenType.String)
                {
                    var flagKey = flag.ToString();

                    return await Serve(IndexOf(variations, flagKey), reason).ConfigureAwait(false);
                }

                return await Serve(0, reason).ConfigureAwait(false);
            }

            if (hashValue is null)
            {
                return await Serve(0, InterleaveReason.NoHashAttribute).ConfigureAwait(false);
            }

            if (!TryDecodeConfig(variations[0], out TConfig control))
            {
                return await Serve(0, InterleaveReason.InvalidConfig).ConfigureAwait(false);
            }

            if (!TryDecodeConfig(variations[1], out TConfig treatment))
            {
                logger.LogError("Interleave ranker '{Ranker}' of '{InterleavingKey}' has a config that does not decode into {ConfigType}, serving the first ranker", variations[1]?.Key, key, typeof(TConfig).Name);

                return await Serve(0, InterleaveReason.InvalidConfig).ConfigureAwait(false);
            }

            IList<T> controlList;
            IList<T> treatmentList;

            using (var treatmentCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                var controlTask = FetchList(options.GetList, control, cancellationToken);
                var treatmentTask = FetchList(options.GetList, treatment, treatmentCancellation.Token);

                try
                {
                    controlList = await controlTask.ConfigureAwait(false);
                }
                catch
                {
                    try
                    {
                        treatmentCancellation.Cancel();
                    }
                    catch (AggregateException ex)
                    {
                        logger.LogError(ex, "A callback registered on the interleave ranker's cancellation token threw");
                    }

                    try
                    {
                        await treatmentTask.ConfigureAwait(false);
                    }
                    catch
                    {
                    }

                    throw;
                }

                try
                {
                    treatmentList = await treatmentTask.ConfigureAwait(false);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Interleave ranker '{Ranker}' of '{InterleavingKey}' failed, serving the first ranker", variations[1]?.Key, key);

                    return NotInterleaved(variations[0]?.Key, InterleaveReason.RankerFailed, controlList);
                }
            }

            var lists = new[] { controlList, treatmentList };
            var ids = new string[2][];

            for (var ranker = 0; ranker < 2; ranker++)
            {
                ids[ranker] = new string[lists[ranker].Count];

                for (var i = 0; i < lists[ranker].Count; i++)
                {
                    var id = getItemId(lists[ranker][i]);

                    if (string.IsNullOrEmpty(id))
                    {
                        logger.LogError("Interleave needs an id for every item of '{InterleavingKey}', serving the first ranker", key);

                        return NotInterleaved(variations[0]?.Key, InterleaveReason.NoItemId, controlList);
                    }

                    ids[ranker][i] = id;
                }
            }

            var seed = definition.Seed ?? string.Empty;
            var picks = TeamDraft(ids, round => FirstPicker(seed, rankingId, round), options.MaxItems);

            var result = new List<T>(picks.Count);
            var meta = new List<InterleavedItem>(picks.Count);

            foreach (var pick in picks)
            {
                result.Add(lists[pick.Ranker][pick.Index]);
                meta.Add(new InterleavedItem
                {
                    ItemId = ids[pick.Ranker][pick.Index],
                    Variation = variations[pick.Ranker]?.Key,
                    Position = meta.Count,
                    Competitive = pick.Competitive
                });
            }

            ReportExposure(environment, new InterleaveExposure
            {
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ExperimentId = definition.TrackingKey,
                RankingId = rankingId,
                HashAttribute = definition.HashAttribute,
                HashValue = hashValue,
                Items = meta
            });

            return new InterleaveResult<T>
            {
                Result = result,
                InExperiment = true,
                RankingId = rankingId,
                TrackingProps = new InterleaveTrackingProps
                {
                    ExperimentId = definition.TrackingKey,
                    RankingId = rankingId
                }
            };
        }

        /// <summary>
        /// Merges two rankers' lists of ids. Each round both rankers pick their highest item not placed yet, in the
        /// order <paramref name="firstPicker"/> gives for the round.
        /// </summary>
        internal static IList<DraftPick> TeamDraft(string[][] ids, Func<int, int> firstPicker, int? maxItems)
        {
            var picks = new List<DraftPick>();
            var taken = new HashSet<string>(StringComparer.Ordinal);
            var cursors = new int[2];

            int Next(int ranker)
            {
                var list = ids[ranker];
                var c = cursors[ranker];

                while (c < list.Length && taken.Contains(list[c]))
                {
                    c++;
                }

                cursors[ranker] = c;

                return c < list.Length ? c : -1;
            }

            void Place(int ranker, int index, bool competitive)
            {
                taken.Add(ids[ranker][index]);
                cursors[ranker] = index + 1;
                picks.Add(new DraftPick(ranker, index, competitive));
            }

            bool Capped(int count) => maxItems.HasValue && picks.Count + count > maxItems.Value;

            for (var round = 0; ; round++)
            {
                var a = Next(0);
                var b = Next(1);

                if (a < 0 || b < 0)
                {
                    var ranker = a < 0 ? 1 : 0;

                    for (var index = a < 0 ? b : a; index >= 0 && !Capped(1); index = Next(ranker))
                    {
                        Place(ranker, index, false);
                    }

                    return picks;
                }

                var first = firstPicker(round);
                var firstIndex = first == 0 ? a : b;
                var secondIndex = first == 0 ? b : a;

                if (ids[0][a] == ids[1][b])
                {
                    if (Capped(1))
                    {
                        return picks;
                    }

                    Place(first, firstIndex, false);
                    cursors[1 - first] = secondIndex + 1;

                    continue;
                }

                if (Capped(2))
                {
                    if (!Capped(1))
                    {
                        Place(first, firstIndex, false);
                    }

                    return picks;
                }

                Place(first, firstIndex, true);
                Place(1 - first, secondIndex, true);
            }
        }

        /// <summary>
        /// Which ranker picks first in a round: hash(seed, rankingId + ":" + round, 2) &lt; 0.5, an even coin flip.
        /// </summary>
        internal static int FirstPicker(string seed, string rankingId, int round) =>
            HashUtilities.Hash(seed, rankingId + ":" + round.ToString(CultureInfo.InvariantCulture), 2) < 0.5 ? 0 : 1;

        private static async Task<IList<T>> FetchList<T, TConfig>(Func<TConfig, CancellationToken, Task<IList<T>>> getList, TConfig config, CancellationToken cancellationToken)
        {
            var task = getList(config, cancellationToken);

            if (task is null)
            {
                throw new InvalidOperationException("Interleave GetList returned no task");
            }

            var items = await task.ConfigureAwait(false);

            if (items is null)
            {
                throw new InvalidOperationException("Interleave GetList returned no list");
            }

            return items;
        }

        private static IList<T> Cap<T>(IList<T> items, int? maxItems) =>
            maxItems.HasValue && items.Count > maxItems.Value ? items.Take(maxItems.Value).ToList() : items;

        private static bool TryDecodeConfig<TConfig>(InterleavingVariation variation, out TConfig config)
        {
            try
            {
                config = InterleavingUtilities.DecodeConfig<TConfig>(variation);

                return true;
            }
            catch (Exception)
            {
                config = default;

                return false;
            }
        }

        private static int IndexOf(IList<InterleavingVariation> variations, string key)
        {
            for (var i = 0; i < variations.Count; i++)
            {
                if (variations[i]?.Key == key)
                {
                    return i;
                }
            }

            return -1;
        }

        private static void ReportExposure(InterleaveEnvironment environment, InterleaveExposure exposure)
        {
            if (environment.OnExposure is null)
            {
                if (environment.IsFirstUnrecordedExposure?.Invoke() == true)
                {
                    environment.Logger.LogWarning("Interleave exposures are not being recorded: set InterleaveExposureCallback");
                }

                return;
            }

            try
            {
                environment.OnExposure(exposure);
            }
            catch (Exception ex)
            {
                environment.Logger.LogError(ex, "The interleave exposure callback threw for '{ExperimentId}'", exposure.ExperimentId);
            }
        }

        /// <summary>
        /// The hash attribute's value as the exposure records it, or null when it is missing or falsy as JavaScript
        /// tests it: null, false, 0, NaN and "".
        /// </summary>
        internal static string HashText(JToken value)
        {
            if (value is null)
            {
                return null;
            }

            switch (value.Type)
            {
                case JTokenType.Null:
                case JTokenType.Undefined:
                    return null;
                case JTokenType.Boolean:
                    return value.Value<bool>() ? "true" : null;
                case JTokenType.Integer:
                case JTokenType.Float:
                    var number = ConditionEvaluationProvider.DoubleValue(value);
                    return number == 0 || double.IsNaN(number) ? null : ConditionEvaluationProvider.JavaScriptNumberText(number);
                case JTokenType.String:
                case JTokenType.Date:
                    var text = ConditionEvaluationProvider.StringValue(value);
                    return string.IsNullOrEmpty(text) ? null : text;
                case JTokenType.Object:
                    return "[object Object]";
                case JTokenType.Array:
                    return string.Join(",", value.Select(x => x.Type == JTokenType.Null || x.Type == JTokenType.Undefined ? string.Empty : HashText(x) ?? JavaScriptText(x)));
                default:
                    return value.ToString();
            }
        }

        private static string JavaScriptText(JToken value)
        {
            switch (value.Type)
            {
                case JTokenType.Boolean:
                    return value.Value<bool>() ? "true" : "false";
                case JTokenType.Integer:
                case JTokenType.Float:
                    return ConditionEvaluationProvider.JavaScriptNumberText(ConditionEvaluationProvider.DoubleValue(value));
                default:
                    return ConditionEvaluationProvider.StringValue(value) ?? string.Empty;
            }
        }

        private static bool IsTruthy(JToken token)
        {
            if (token is null)
            {
                return false;
            }

            switch (token.Type)
            {
                case JTokenType.Null:
                case JTokenType.Undefined:
                    return false;
                case JTokenType.Boolean:
                    return token.Value<bool>();
                case JTokenType.Integer:
                case JTokenType.Float:
                    var number = ConditionEvaluationProvider.DoubleValue(token);
                    return number != 0 && !double.IsNaN(number);
                case JTokenType.String:
                    return token.ToString().Length > 0;
                default:
                    return true;
            }
        }

        private static readonly ConcurrentDictionary<Type, Func<object, string>> MemberIds = new ConcurrentDictionary<Type, Func<object, string>>();

        /// <summary>
        /// The id of an item that carries its own: a string, number or GUID, a JSON value or object with an <c>id</c>, or
        /// an object with an <c>Id</c> property or field. Null when it has none.
        /// </summary>
        internal static Func<T, string> DefaultItemId<T>() => item => ItemId(item);

        private static string ItemId(object item)
        {
            switch (item)
            {
                case null:
                    return null;
                case string text:
                    return text;
                case JValue value:
                    return JsonId(value);
                case JObject json:
                    var id = json["id"];
                    return id is JValue scalar ? JsonId(scalar) : id is null ? null : JavaScriptString(id);
                case JToken _:
                    return null;
                case int _:
                case long _:
                case short _:
                case sbyte _:
                case uint _:
                case ulong _:
                case ushort _:
                case byte _:
                    return Convert.ToString(item, CultureInfo.InvariantCulture);
                case float single:
                    // Widening 0.1f gives 0.10000000149011612, so the double is read from the float's own digits.
                    return ItemId(double.Parse(single.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
                case double number:
                    return double.IsNaN(number) ? null : ConditionEvaluationProvider.JavaScriptNumberText(number);
                case decimal exact:
                    return DecimalId(exact);
                case Guid guid:
                    return guid.ToString();
            }

            var member = MemberIds.GetOrAdd(item.GetType(), FindIdMember);

            return member?.Invoke(item);
        }

        private static int Depth(Type type, Type declaringType)
        {
            var depth = 0;

            for (var current = type; current != null && current != declaringType; current = current.BaseType)
            {
                depth++;
            }

            return depth;
        }

        private static string JsonId(JValue value)
        {
            switch (value.Type)
            {
                case JTokenType.Null:
                case JTokenType.Undefined:
                    return null;
                case JTokenType.Integer when !(value.Value is Enum):
                    return Convert.ToString(value.Value, CultureInfo.InvariantCulture);
                case JTokenType.Float when value.Value is decimal || value.Value is float:
                    return ItemId(value.Value);
                default:
                    return JavaScriptText(value);
            }
        }

        /// <summary>
        /// A decimal as JavaScript writes the number, or with all its digits when that text is not its exact value.
        /// </summary>
        private static string DecimalId(decimal value)
        {
            var text = ConditionEvaluationProvider.JavaScriptNumberText((double)value);

            return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed == value
                ? text
                : value.ToString("0.############################", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// A JSON array or object as JavaScript's String() writes it, so an id made of one keys the item as it does there.
        /// </summary>
        private static string JavaScriptString(JToken token)
        {
            switch (token)
            {
                case JArray array:
                    return string.Join(",", array.Select(x => x is JValue value ? JsonId(value) ?? string.Empty : JavaScriptString(x)));
                case JValue value:
                    return JsonId(value);
                default:
                    return "[object Object]";
            }
        }

        private static Func<object, string> FindIdMember(Type type)
        {
            var property = Best(type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(x => x.CanRead && x.GetIndexParameters().Length == 0));

            if (property != null)
            {
                return item => ItemId(property.GetValue(item));
            }

            var field = Best(type.GetFields(BindingFlags.Public | BindingFlags.Instance));

            if (field != null)
            {
                return item => ItemId(field.GetValue(item));
            }

            return null;

            TMember Best<TMember>(IEnumerable<TMember> members) where TMember : MemberInfo =>
                members
                    .Where(x => string.Equals(x.Name, "Id", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(x => x.Name == "Id" ? 0 : 1)
                    .ThenBy(x => Depth(type, x.DeclaringType))
                    .FirstOrDefault();
        }
    }
}
