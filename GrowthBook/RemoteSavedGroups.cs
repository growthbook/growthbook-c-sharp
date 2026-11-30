using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;

namespace GrowthBook
{
    /// <summary>
    /// A remote saved group keeps its member IDs outside the payload, so evaluation reads a user's membership from
    /// the remote group IDs supplied for them rather than from the group itself.
    /// </summary>
    public static class RemoteSavedGroups
    {
        /// <summary>
        /// The attribute evaluation reads a user's remote saved groups from. Internal attributes start with
        /// <c>__gb_</c>, matching GrowthBook's back end.
        /// </summary>
        public const string RemoteGroupIdsAttribute = "__gb_remoteGroupIds";

        /// <summary>
        /// Returns the attributes with <paramref name="remoteGroupIds"/> set as the user's remote group IDs, or the
        /// attributes themselves when there are none to set.
        /// </summary>
        /// <remarks>
        /// The IDs win over a <c>__gb_remoteGroupIds</c> attribute, as in the reference SDK. The attributes are
        /// copied rather than changed, since they belong to the caller.
        /// </remarks>
        internal static JObject WithRemoteGroupIds(JObject attributes, IEnumerable<string> remoteGroupIds)
        {
            if (remoteGroupIds is null)
            {
                return attributes;
            }

            var merged = attributes?.DeepClone() as JObject ?? new JObject();
            merged[RemoteGroupIdsAttribute] = new JArray(remoteGroupIds);

            return merged;
        }

        private static readonly ConditionalWeakTable<JObject, StrongBox<bool>> RemoteGroupsByPayload = new ConditionalWeakTable<JObject, StrongBox<bool>>();

        /// <summary>
        /// Whether the saved groups include a remote group. Each payload is scanned once.
        /// </summary>
        internal static bool HasRemoteGroups(JObject savedGroups) =>
            savedGroups != null && RemoteGroupsByPayload.GetValue(savedGroups, x => new StrongBox<bool>(
                x.Properties().Any(p => p.Value is JObject entry && entry["type"]?.Type == JTokenType.String && entry["type"].ToString() == "remote"))).Value;

        /// <summary>
        /// Whether the payload has remote groups but the user has no remote group IDs, so every rule using them fails.
        /// </summary>
        internal static bool IsMissingRemoteGroupIds(JObject attributes, IList<string> remoteGroupIds, JObject savedGroups) =>
            remoteGroupIds is null && !(attributes?[RemoteGroupIdsAttribute] is JArray) && HasRemoteGroups(savedGroups);
    }
}
