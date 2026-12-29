namespace GrowthBook.Plugin
{
    /// <summary>
    /// A plugin whose state belongs to one instance, the way a JavaScript SDK plugin is run by each instance for
    /// itself: every instance it is given to works with one of its own.
    /// </summary>
    internal interface IPerInstancePlugin
    {
        /// <summary>
        /// Creates the plugin one instance works with. The instance initialises it and closes it when disposed.
        /// </summary>
        IGrowthBookPlugin CreateForInstance();
    }
}
