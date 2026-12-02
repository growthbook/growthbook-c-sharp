using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace GrowthBook
{
    /// <summary>
    /// Reads back the state an instance evaluates against: attributes, forced variations, URL and
    /// sticky bucket assignments. Every value is a snapshot, so it cannot change the instance.
    /// </summary>
    /// <remarks>
    /// Kept separate from <see cref="IGrowthBook"/> on purpose. This library targets
    /// netstandard2.0, which has no default interface members, so adding one to an existing
    /// public interface would break every consumer that implements it. A caller holding an
    /// <see cref="IGrowthBook"/> asks for this with a type check instead.
    /// </remarks>
    public interface IGrowthBookStateSource
    {
        /// <summary>
        /// Returns the attributes this instance evaluates against. Never null. The result is a
        /// snapshot: changing it does not change the instance, so UpdateAttributes and
        /// MergeAttributes stay the only ways in.
        /// </summary>
        JObject GetAttributes();

        /// <summary>
        /// Returns the variations pinned for QA, keyed by experiment key. Empty when none are set,
        /// never null. The result is a read-only snapshot.
        /// </summary>
        IReadOnlyDictionary<string, int> GetForcedVariations();

        /// <summary>
        /// Returns the page URL this instance evaluates against, or an empty string when none is set.
        /// </summary>
        string GetUrl();

        /// <summary>
        /// Returns the sticky bucket assignment documents, keyed by attribute. Empty when sticky
        /// bucketing is not in use, never null. Each document is a copy, since evaluation keeps
        /// writing to the live ones.
        /// </summary>
        IReadOnlyDictionary<string, StickyAssignmentsDocument> GetStickyBucketAssignmentDocs();
    }
}
