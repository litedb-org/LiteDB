using System;
using System.Linq;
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
        /// Count the changed pages for a diagnostic query on any thread. The owner may commit and dispose
        /// this snapshot meanwhile, which is no damage: it has no changed pages then. An ENSURE here (as in
        /// <see cref="GetWritablePages"/>, for the owner) would stop the engine and mark the file (#3202).
        /// Reads only page flags, never a buffer, which may belong to the disk writer or another page by now.
        /// </summary>
        internal int CountModifiedPages()
        {
            if (_disposed || _mode == LockMode.Read) return 0;

            var count = UnsynchronizedCopy.Of<BasePage>(_localPages.Values).Count(x => x.OwnsBuffer && x.IsDirty);

            return _collectionPage != null && _collectionPage.OwnsBuffer && _collectionPage.IsDirty ? count + 1 : count;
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
