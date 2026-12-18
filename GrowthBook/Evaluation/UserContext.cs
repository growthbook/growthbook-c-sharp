using System;
using System.Collections.Generic;
using GrowthBook.Services;
using Newtonsoft.Json.Linq;

namespace GrowthBook.Evaluation
{
    /// <summary>
    /// Per-request context carrying one user's data into an evaluation.
    /// </summary>
    /// <remarks>
    /// Public because <see cref="MultiUser.GrowthBookClient"/> takes one per call: a client serving
    /// many users is handed the user with the question rather than holding them.
    /// </remarks>
    public class UserContext
    {
        /// <summary>User attributes used for targeting and experiment assignment (e.g. id, country, plan).</summary>
        public JObject Attributes { get; set; } = new JObject();

        /// <summary>Attribute overrides applied on top of <see cref="Attributes"/>. Takes highest precedence.</summary>
        public JObject AttributeOverrides { get; set; } = new JObject();

        /// <summary>
        /// The user's remote saved groups. Takes precedence over a <c>__gb_remoteGroupIds</c> attribute. Leave it null
        /// rather than empty while the groups are unresolved: an empty list says the user belongs to none, which lets
        /// every "not in group" rule pass. Read during the call rather than copied, like <see cref="Attributes"/>, so it
        /// must not change while a call that uses it is running.
        /// </summary>
        public IList<string> RemoteGroupIds { get; set; }

        /// <summary>The URL of the current page. Used for URL-based targeting rules.</summary>
        public string Url { get; set; }

        /// <summary>Force specific experiments to always assign a specific variation for this user. Used for QA.</summary>
        public IDictionary<string, int>   ForcedVariations { get; set; }

        /// <summary>
        /// Per-request tracking callback. Runs in addition to <see cref="Options.TrackingCallback"/>, which is not
        /// replaced: setting both means both are invoked for the same exposure, so do not send both to the same
        /// analytics sink. The two live in separate contexts by design — the global one is the application's,
        /// this one belongs to the request.
        /// </summary>
        public Action<Experiment, ExperimentResult> TrackingCallback { get; set; }

        /// <summary>
        /// Per-request feature usage callback, told a feature's value when it is first seen or changes. Runs in addition
        /// to <see cref="Options.OnFeatureUsage"/>.
        /// </summary>
        public Action<string, FeatureResult> OnFeatureUsage { get; set; }

        /// <summary>
        /// The value last seen for each feature, reported to the feature usage callbacks if any were set, so an unchanged
        /// value is not reported again. Left null, <see cref="MultiUser.GrowthBookClient"/> deduplicates within a single call only. Supply a
        /// dictionary - and keep it for as long as the request lives - to deduplicate across every evaluation it makes.
        /// </summary>
        public IDictionary<string, string> TrackedFeatureUsage { get; set; }

        /// <summary>
        /// Sticky bucket service for this call. <see cref="MultiUser.GrowthBookClient"/> uses it instead of
        /// <see cref="Options.StickyBucketService"/> when set.
        /// </summary>
        public IStickyBucketService StickyBucketService { get; set; }

        /// <summary>
        /// The user's saved sticky bucket assignments, keyed by <c>attribute||value</c>. New assignments are written
        /// back here. Left null, <see cref="MultiUser.GrowthBookClient"/> loads them from the sticky bucket service
        /// for each call.
        /// </summary>
        public IDictionary<string, StickyAssignmentsDocument> StickyBucketAssignmentDocs { get; set; }

        /// <summary>
        /// Keys of the experiment assignments already reported to the tracking callbacks, so the same exposure
        /// is not sent twice. Left null, <see cref="MultiUser.GrowthBookClient"/> deduplicates within a single call
        /// only. Supply a set - and keep it for as long as the request lives - to deduplicate across every
        /// evaluation the request makes.
        /// </summary>
        public ISet<string> TrackedExperiments { get; set; }
    }
}
