namespace GrowthBook
{
    /// <summary>
    /// Reports the endpoint configuration an instance was built with.
    /// </summary>
    /// <remarks>
    /// Kept separate from <see cref="IGrowthBook"/> on purpose. This library targets
    /// netstandard2.0, which has no default interface members, so adding one to an existing
    /// public interface would break every consumer that implements it. A caller holding an
    /// <see cref="IGrowthBook"/> asks for this with a type check instead.
    /// </remarks>
    public interface IGrowthBookApiInfoSource
    {
        /// <summary>
        /// Gets the host, client key and both resolved URLs.
        /// </summary>
        ApiInfo GetApiInfo();

        /// <summary>
        /// Gets the configured host, without a path.
        /// </summary>
        string GetApiHost();

        /// <summary>
        /// Gets the key that authenticates this SDK against the host.
        /// </summary>
        string GetClientKey();
    }
}
