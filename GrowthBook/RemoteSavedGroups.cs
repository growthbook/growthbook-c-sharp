using System.Collections.Generic;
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
    }
}
