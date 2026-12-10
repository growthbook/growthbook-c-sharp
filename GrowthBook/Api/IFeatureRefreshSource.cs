using System;

namespace GrowthBook.Api
{
    public interface IFeatureRefreshSource
    {
        /// <summary>
        /// Registers a handler for every refresh and returns the handle that removes it again. A handler may dispose
        /// its own handle while it is being notified, so a source notifies from a copy of its handlers.
        /// </summary>
        IDisposable SubscribeToRefresh(Action<FeatureRefresh> handler);
    }
}
