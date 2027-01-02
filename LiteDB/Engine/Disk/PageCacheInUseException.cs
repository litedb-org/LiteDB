using System;

namespace LiteDB.Engine
{
    /// <summary>
    /// The page cache cannot be released yet, because a call that was running when the engine closed still holds a
    /// page. That call releases the cache when it ends, so for a close this is no failure.
    /// </summary>
    internal sealed class PageCacheInUseException : InvalidOperationException
    {
        internal PageCacheInUseException(string message) : base(message) { }
    }
}
