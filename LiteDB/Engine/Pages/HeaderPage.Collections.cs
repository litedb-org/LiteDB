using System;
using System.Linq;
using System.Text;
using System.Threading;

namespace LiteDB.Engine
{
    internal partial class HeaderPage
    {
        // Type, end of the name and page ID of one entry in the collection map.
        private const int COLLECTION_ENTRY_OVERHEAD = 1 + 1 + 4;

        private bool _collectionsShared;
        private int _reservedCollectionBytes;

        /// <summary>
        /// The collection map as it is now, for a snapshot: it never changes. Call inside <see cref="PublicationLock"/>.
        /// </summary>
        internal BsonDocument ShareCollections()
        {
            _collectionsShared = true;

            return _collections;
        }

        /// <summary>
        /// The collection map to change: a copy when a snapshot has the current one. Call inside <see cref="PublicationLock"/>.
        /// </summary>
        private BsonDocument ChangeCollections()
        {
            if (_collectionsShared)
            {
                _collections = new BsonDocument(_collections.RawValue);
                _collectionsShared = false;
            }

            return _collections;
        }

        /// <summary>
        /// Keep space in the header page for a name that the commit of this transaction adds, in place of
        /// <paramref name="oldName"/> when it renames a collection. The names of all open transactions count: a commit
        /// that finds no space would stop the engine. False when the name does not fit.
        /// </summary>
        internal bool TryReserveCollection(TransactionPages transaction, string newName, string oldName = null)
        {
            var bytes = Encoding.UTF8.GetByteCount(newName) + COLLECTION_ENTRY_OVERHEAD;

            lock (this.PublicationLock)
            {
                // The name as stored: in another case it can have another length. A shorter new name frees space only
                // with the commit.
                var stored = oldName == null ? null : _collections.Keys.FirstOrDefault(x => x.Equals(oldName, StringComparison.OrdinalIgnoreCase));
                if (stored != null) bytes = Math.Max(0, bytes - Encoding.UTF8.GetByteCount(stored) - COLLECTION_ENTRY_OVERHEAD);

                if (_collections.GetBytesCount(true) + Volatile.Read(ref _reservedCollectionBytes) + bytes > COLLECTIONS_SIZE) return false;

                Interlocked.Add(ref _reservedCollectionBytes, bytes);
                Interlocked.Add(ref transaction.ReservedCollectionBytes, bytes);
            }

            return true;
        }

        /// <summary>
        /// The transaction ended: its names are in the collection map, or were rolled back. Takes no lock, because every
        /// transaction ends here, also those that a close ends: a commit holds <see cref="PublicationLock"/> while it
        /// writes the log.
        /// </summary>
        internal void ReleaseReservedCollections(TransactionPages transaction)
        {
            var bytes = Interlocked.Exchange(ref transaction.ReservedCollectionBytes, 0);

            if (bytes != 0) Interlocked.Add(ref _reservedCollectionBytes, -bytes);
        }
    }
}
