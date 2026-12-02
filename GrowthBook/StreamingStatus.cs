using System;

namespace GrowthBook
{
    /// <summary>
    /// Whether background streaming is actually running.
    /// </summary>
    public enum StreamingState
    {
        /// <summary>
        /// Streaming was not asked for.
        /// </summary>
        Disabled,

        /// <summary>
        /// Asked for, but nothing has been loaded yet, so whether the API supports it is still unknown.
        /// </summary>
        Pending,

        /// <summary>
        /// Running: feature updates arrive in the background.
        /// </summary>
        Active,

        /// <summary>
        /// Asked for, but not running. <see cref="StreamingStatus.Reason"/> says why.
        /// </summary>
        Unavailable,

        /// <summary>
        /// The feature repository or refresh worker in use does not report it, so it is not known.
        /// </summary>
        Unknown
    }

    /// <summary>
    /// Reports whether background streaming is running, and why it is not.
    /// </summary>
    /// <remarks>
    /// Setting up streaming can fail in ways an application has no other way to notice: the API may not
    /// support it, or the connection may never come up. Those failures are logged, but the SDK builds a
    /// logger factory with no providers when the caller supplies none, so by default the log goes
    /// nowhere and the application silently serves a payload that never updates.
    /// </remarks>
    public sealed class StreamingStatus
    {
        /// <summary>
        /// Creates a status. Public so that a custom <see cref="IStreamingStatusSource"/> can report one.
        /// </summary>
        public StreamingStatus(StreamingState state, string reason = null)
        {
            State = state;
            Reason = reason;
        }

        /// <summary>
        /// The current state of background streaming.
        /// </summary>
        public StreamingState State { get; }

        /// <summary>
        /// Why streaming is not running, or null when it is running, was never asked for, or is not reported.
        /// </summary>
        public string Reason { get; }

        /// <summary>
        /// Whether feature updates are arriving in the background right now.
        /// </summary>
        public bool IsActive => State == StreamingState.Active;

        /// <summary>Streaming was not asked for.</summary>
        public static StreamingStatus Disabled { get; } = new StreamingStatus(StreamingState.Disabled, null);

        /// <summary>Asked for, but not yet known whether it will run.</summary>
        public static StreamingStatus Pending { get; } = new StreamingStatus(StreamingState.Pending, null);

        /// <summary>Running.</summary>
        public static StreamingStatus Active { get; } = new StreamingStatus(StreamingState.Active, null);

        /// <summary>Not reported by the feature repository or refresh worker in use.</summary>
        public static StreamingStatus Unknown { get; } = new StreamingStatus(StreamingState.Unknown, null);

        /// <summary>Asked for, but not running, for the given reason.</summary>
        public static StreamingStatus Unavailable(string reason) =>
            new StreamingStatus(StreamingState.Unavailable, reason ?? "unknown reason");

        public override string ToString() =>
            Reason is null ? State.ToString() : $"{State}: {Reason}";
    }
}
