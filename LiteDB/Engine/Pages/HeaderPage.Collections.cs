using System;
using System.Text;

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

            // A shorter name frees space only with the commit.
            if (oldName != null) bytes = Math.Max(0, bytes - Encoding.UTF8.GetByteCount(oldName) - COLLECTION_ENTRY_OVERHEAD);

            lock (this.PublicationLock)
            {
                if (_collections.GetBytesCount(true) + _reservedCollectionBytes + bytes > COLLECTIONS_SIZE) return false;

                _reservedCollectionBytes += bytes;
                transaction.ReservedCollectionBytes += bytes;
            }

            return true;
        }

        /// <summary>
        /// The transaction ended: its names are in the collection map, or were rolled back.
        /// </summary>
        internal void ReleaseReservedCollections(TransactionPages transaction)
        {
            lock (this.PublicationLock)
            {
                _reservedCollectionBytes -= transaction.ReservedCollectionBytes;
                transaction.ReservedCollectionBytes = 0;
            }
        }
    }
}
