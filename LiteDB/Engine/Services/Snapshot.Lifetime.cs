using System;
using System.Threading;

namespace LiteDB.Engine
{
    internal partial class Snapshot
    {
        // 0 only while this snapshot holds a pin: a failed constructor must not release another one's.
        private int _pinReleased = 1;

        internal void ReleaseSnapshotPin()
        {
            if (Interlocked.Exchange(ref _pinReleased, 1) == 0)
            {
                _walIndex.UnpinSnapshot(_readVersion);
            }
        }

        /// <summary>
        /// The changed pages in memory, for a thread that does not use this snapshot: an estimate while
        /// the call that does adds or releases pages, and never a failure.
        /// </summary>
        internal int EstimateModifiedPages()
        {
            var count = 0;
            if (_mode == LockMode.Read) return count;
            try
            {
                if (_collectionPage != null && _collectionPage.OwnsBuffer && _collectionPage.IsDirty) count++;
                foreach (var page in _localPages.Values)
                {
                    if (page.OwnsBuffer && page.IsDirty) count++;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is NullReferenceException || ex is IndexOutOfRangeException)
            {
                // The dictionary changed under this enumeration.
            }
            return count;
        }

        public void Dispose()
        {
            if (_disposed) return;
            try
            {
                this.Clear();
                _disposed = true;
                if (_mode == LockMode.Read && _collectionPage != null)
                {
                    _collectionPage.Buffer.Release();
                }
                if (_mode == LockMode.Write) _locker.ExitLock(_collectionName, _transPages.LockOwner);
            }
            finally
            {
                this.ReleaseSnapshotPin();
            }
        }
    }
}
