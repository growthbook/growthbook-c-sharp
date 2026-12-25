using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using GrowthBook.Extensions;
using GrowthBook.Evaluation;
using GrowthBook.Utilities;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GrowthBook.Providers
{
    internal sealed class FeatureEvaluationProvider
    {
        private readonly ILogger _logger;
        private readonly IConditionEvaluationProvider _conditionEvaluator;

        public FeatureEvaluationProvider(
            ILogger logger,
            IConditionEvaluationProvider conditionEvaluator)
        {
            _logger = logger;
            _conditionEvaluator = conditionEvaluator;
        }

        internal ExperimentEvaluationProvider ExperimentEvaluator { get; set; }

        /// <summary>
        /// Evaluates a feature, and reports its value to the feature usage callbacks, as <c>getFeatureResult</c> does in
        /// the JavaScript SDK: prerequisites included, since they are evaluated through here too, and so are rules that force
        /// a value. Only a value forced from outside the payload, with the <c>override</c> source, is left out.
        /// </summary>
        public FeatureResult EvaluateFeature(string featureId, EvaluationContext context)
        {
            var result = EvaluateFeatureRules(featureId, context);

            if (result.Source != FeatureResult.SourceId.Override)
            {
                ReportFeatureUsage(featureId, result, context);
            }

            return result;
        }

        private FeatureResult EvaluateFeatureRules(string featureId, EvaluationContext context)
        {
            try
            {
                // evaluatedFeatures = evaluatedFeatures ?? new HashSet<string>();

                if (context.Stack.EvaluatedFeatures.Contains(featureId))
                {
                    return GetFeatureResult(default, FeatureResult.SourceId.CyclicPrerequisite);
                }

                context.Stack.EvaluatedFeatures.Add(featureId);

                if (!context.Global.Features.TryGetValue(featureId, out Feature feature))
                {
                    return GetFeatureResult(null, FeatureResult.SourceId.UnknownFeature);
                }

                _logger.LogDebug("Evaluating feature '{FeatureId}' with {RuleCount} rules", featureId,
                    feature?.Rules?.Count ?? 0);

                var ruleIndex = 0;

                var snapshot = new HashSet<string>(context.Stack.EvaluatedFeatures);
                foreach (FeatureRule rule in feature?.Rules ?? Enumerable.Empty<FeatureRule>())
                {
                    ruleIndex++;
                    if (rule.ParentConditions != null)
                    {
                        var passedPrerequisiteEvaluations = true;

                        foreach (var parentCondition in rule.ParentConditions)
                        {
                            // Use a fresh copy of the evaluated feature ids to avoid
                            // incorrectly flagging repeated prerequisite evaluations as cycles
                            context.Stack.EvaluatedFeatures = new HashSet<string>(snapshot); // reset
                            var parentResult = EvaluateFeature(parentCondition.Id, context);

                            // Don't continue evaluating if the prerequisite conditions have cycles.
                            if (parentResult.Source == FeatureResult.SourceId.CyclicPrerequisite)
                            {
                                _logger.LogWarning(
                                    "Detected cyclic prerequisite while evaluating parent feature '{ParentId}' for feature '{FeatureId}'. Evaluated: {EvaluatedFeatures}",
                                    parentCondition.Id, featureId, string.Join(",", context.Stack.EvaluatedFeatures));
                                return GetFeatureResult(default, FeatureResult.SourceId.CyclicPrerequisite);
                            }

                            var evaluationObject = new JObject { ["value"] = parentResult.Value };

                            var isSuccess = EvalConditionSafely(evaluationObject,
                                parentCondition.Condition ?? new JObject(), context.Global.SavedGroups);

                            if (!isSuccess)
                            {
                                // When the parent evaluation is gated we'll treat that as a complete failure.

                                if (parentCondition.Gate)
                                {
                                    _logger.LogDebug(
                                        "Rule {RuleIndex}: Gated prerequisite '{ParentId}' failed for feature '{FeatureId}', aborting",
                                        ruleIndex, parentCondition.Id, featureId);
                                    return GetFeatureResult(default, FeatureResult.SourceId.Prerequisite);
                                }

                                passedPrerequisiteEvaluations = false;
                                _logger.LogDebug(
                                    "Rule {RuleIndex}: Prerequisite '{ParentId}' did not pass for feature '{FeatureId}', continuing to next rule",
                                    ruleIndex, parentCondition.Id, featureId);
                                break;
                            }
                        }

                        if (!passedPrerequisiteEvaluations)
                        {
                            continue;
                        }
                    }

                    if (rule.Filters?.Any() == true && ExperimentUtilities.IsFilteredOut(rule.Filters, context.GetAttributes(), _logger))
                    {
                        continue;
                    }

                    if (!rule.Condition.IsNull() &&
                        !EvalConditionSafely(context.GetAttributes(), rule.Condition, context.Global.SavedGroups))
                    {
                        _logger.LogDebug("Rule {RuleIndex}: attribute condition did not match, continuing", ruleIndex);
                        continue;
                    }

                    if (!rule.Force.IsNull())
                    {
                        // The fallback attribute is only used along with sticky bucketing, as in the JS SDK
                        var rolloutFallbackAttribute = context.Global.StickyBucketService != null && !rule.DisableStickyBucketing ? rule.FallbackAttribute : null;

                        if (!ExperimentUtilities.IsIncludedInRollout(rule.Seed ?? featureId, context.GetAttributes(), rule.HashAttribute, rolloutFallbackAttribute,
                                rule.Range, rule.Coverage, rule.HashVersion, _logger))
                        {
                            _logger.LogDebug("Rule {RuleIndex}: excluded by rollout/coverage, continuing", ruleIndex);
                            continue;
                        }

                        if (rule.Tracks?.Any() == true)
                        {
                            foreach (var trackData in rule.Tracks)
                            {
                                if (trackData?.Experiment == null || trackData.Result == null)
                                {
                                    continue;
                                }

                                ExperimentEvaluator.TrackExposure(trackData.Experiment, trackData.Result, context);
                            }
                        }

                        // Subscribers hear about a forced evaluation too; there is no experiment behind
                        // it, which is what the null stands for. Notification only - there is no
                        // assignment to record, and recording one would need an experiment key.
                        context.Global.OnSubscriberNotification?.Invoke(null, new ExperimentResult
                        {
                            InExperiment = false,
                            Value = rule.Force
                        });

                        _logger.LogDebug("Rule {RuleIndex}: returning forced value for feature '{FeatureId}'",
                            ruleIndex, featureId);
                        return GetFeatureResult(rule.Force, FeatureResult.SourceId.Force);
                    }

                    var experiment = new Experiment
                    {
                        Variations = rule.Variations,
                        Key = rule.Key ?? featureId,
                        Coverage = rule.Coverage,
                        Weights = rule.Weights,
                        HashAttribute = rule.HashAttribute,
                        FallbackAttribute = rule.FallbackAttribute,
                        DisableStickyBucketing = rule.DisableStickyBucketing,
                        BucketVersion = rule.BucketVersion,
                        MinBucketVersion = rule.MinBucketVersion,
                        Namespace = rule.Namespace,
                        Meta = rule.Meta,
                        Ranges = rule.Ranges,
                        Name = rule.Name,
                        Phase = rule.Phase,
                        Seed = rule.Seed,
                        Filters = rule.Filters,
                        HashVersion = rule.HashVersion,
                        Condition = rule.Condition
                    };

                    var result = ExperimentEvaluator.RunExperiment(experiment, featureId, context);

                    context.Global.OnExperimentAssigned?.Invoke(experiment, result);

                    if (!result.InExperiment || result.Passthrough)
                    {
                        continue;
                    }

                    context.Global.OnSubscriberNotification?.Invoke(experiment, result);

                    return GetFeatureResult(result.Value, FeatureResult.SourceId.Experiment, experiment, result);
                }

                _logger.LogDebug("No rules matched for feature '{FeatureId}', returning default value", featureId);
                return GetFeatureResult(feature.DefaultValue ?? null, FeatureResult.SourceId.DefaultValue);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Encountered an unhandled exception while executing '{nameof(EvaluateFeature)}'");

                if (!context.Global.Features.TryGetValue(featureId, out Feature feature))
                {
                    return GetFeatureResult(null, FeatureResult.SourceId.UnknownFeature);
                }

                return GetFeatureResult(feature.DefaultValue ?? null, FeatureResult.SourceId.DefaultValue);
            }
        }

        /// <summary>
        /// Evaluates a condition, failing it instead of throwing when it is malformed.
        /// </summary>
        private bool EvalConditionSafely(JToken attributes, JObject condition, JObject savedGroups)
        {
            try
            {
                return _conditionEvaluator.EvalCondition(attributes, condition, savedGroups);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Condition evaluation failed, treating the condition as not matching");
                return false;
            }
        }

        /// <summary>
        /// Tells the feature usage callbacks a feature's value, unless it is the value last seen for that feature. As in
        /// the JavaScript SDK, a value is recorded as seen even while no callback is set. Each callback is guarded
        /// separately, so a throwing one changes neither the result nor the others.
        /// </summary>
        private void ReportFeatureUsage(string featureId, FeatureResult result, EvaluationContext context)
        {
            var tracked = context.User.TrackedFeatureUsage;

            if (tracked != null && !ClaimFeatureUsage(tracked, featureId, SerializeUsedValue(result.Value)))
            {
                return;
            }

            var global = context.Global.OnFeatureUsage;
            var perUser = context.User.OnFeatureUsage;

            if (global != null)
            {
                try
                {
                    global(featureId, result, context.User);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "The feature usage callback threw for feature '{FeatureId}'", featureId);
                }
            }

            if (perUser != null)
            {
                try
                {
                    perUser(featureId, result);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "The per-request feature usage callback threw for feature '{FeatureId}'", featureId);
                }
            }
        }

        /// <summary>
        /// Serializes a value as <c>JSON.stringify</c> does, which the JavaScript SDK compares values by, so a number
        /// written as <c>1</c> in one place and <c>1.0</c> in another is the same value.
        /// </summary>
        private static string SerializeUsedValue(JToken value)
        {
            if (value is null)
            {
                return "null";
            }

            if (value is JValue plain && !IsIntegralFloat(plain))
            {
                return plain.ToString(Formatting.None);
            }

            if (!IntegralFloats(value).Any())
            {
                return value.ToString(Formatting.None);
            }

            var copy = value.DeepClone();

            foreach (var number in IntegralFloats(copy).ToList())
            {
                number.Value = number.Value is decimal exact ? (long)exact : (long)Convert.ToDouble(number.Value, System.Globalization.CultureInfo.InvariantCulture);
            }

            return copy.ToString(Formatting.None);
        }

        private static IEnumerable<JValue> IntegralFloats(JToken value) =>
            (value is JContainer container ? container.DescendantsAndSelf() : new[] { value }).OfType<JValue>().Where(IsIntegralFloat);

        private static bool IsIntegralFloat(JValue value)
        {
            if (value.Type != JTokenType.Float)
            {
                return false;
            }

            if (value.Value is decimal exact)
            {
                return decimal.Truncate(exact) == exact && Math.Abs(exact) < 9e18m;
            }

            var number = Convert.ToDouble(value.Value, System.Globalization.CultureInfo.InvariantCulture);

            return Math.Floor(number) == number && Math.Abs(number) < 9e18;
        }

        /// <summary>
        /// Records the value as reported, and says whether it is new. The check and the update are one step, so threads
        /// evaluating the same feature at once report a value once: compare-and-swap on a concurrent dictionary, which the
        /// hot path of a shared instance uses, and a lock on any other.
        /// </summary>
        private static bool ClaimFeatureUsage(IDictionary<string, string> tracked, string featureId, string value)
        {
            if (tracked is ConcurrentDictionary<string, string> concurrent)
            {
                while (true)
                {
                    if (concurrent.TryGetValue(featureId, out var previous))
                    {
                        if (previous == value)
                        {
                            return false;
                        }

                        if (concurrent.TryUpdate(featureId, value, previous))
                        {
                            return true;
                        }
                    }
                    else if (concurrent.TryAdd(featureId, value))
                    {
                        return true;
                    }
                }
            }

            lock (tracked)
            {
                if (tracked.TryGetValue(featureId, out var previous) && previous == value)
                {
                    return false;
                }

                tracked[featureId] = value;

                return true;
            }
        }

        private FeatureResult GetFeatureResult(JToken value, string source, Experiment experiment = null,
            ExperimentResult experimentResult = null)
        {
            return new FeatureResult
            {
                Value = value, Source = source, Experiment = experiment, ExperimentResult = experimentResult
            };
        }
    }
}
