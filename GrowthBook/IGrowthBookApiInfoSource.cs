namespace GrowthBook
{
    /// <summary>
    /// Reports the API host and client key an instance or client was configured with. A custom
    /// feature repository may fetch from somewhere else.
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
        /// Gets the API host and client key.
        /// </summary>
        ApiInfo GetApiInfo();

        /// <summary>
        /// Gets the client key, or an empty string when none is set.
        /// </summary>
        string GetClientKey();
    }
}
