namespace GrowthBook
{
    /// <summary>
    /// Implemented by components that know whether background streaming is running.
    /// </summary>
    /// <remarks>
    /// Kept apart from <see cref="IGrowthBookFeatureRefreshWorker"/> and
    /// <see cref="IGrowthBookFeatureRepository"/> so that adding it breaks no existing implementor;
    /// callers test for it rather than requiring it.
    /// </remarks>
    public interface IStreamingStatusSource
    {
        /// <summary>
        /// Whether background streaming is running, and why it is not.
        /// </summary>
        StreamingStatus StreamingStatus { get; }
    }
}
