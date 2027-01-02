using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class Snapshot
    {
        // The live header already names pages and free lists of commits this
        // snapshot cannot see: a grouped commit waiting for its barrier is above
        // the reader's durable cap. Page views take their range and list heads
        // from this snapshot's own view, never from the live header alone.

        /// <summary>
        /// Whether this snapshot has an image of the page: in its own pages, in the WAL at its
        /// version, or in the data file. Pages past the last page of its header without such a frame
        /// belong to commits this snapshot cannot see, or to unwritten reservations. The data file can
        /// be longer than that (initial size, a write that a crash cut off): there it has only zeros.
        /// </summary>
        internal bool HasPage(uint pageID)
        {
            if (pageID == 0) return true;
            if (pageID > _header.LastPageID) return false;
            if (_localPages.ContainsKey(pageID)) return true;
            if ((_mode == LockMode.Write || _collectionName == "$") && _transPages.DirtyPages.ContainsKey(pageID)) return true;
            if (pageID < _disk.GetFileLength(FileOrigin.Data) / PAGE_SIZE && pageID <= this.LastPageID) return true;
            return _walIndex.GetPageIndex(pageID, _readVersion, out _) != long.MaxValue;
        }

        private uint? _lastPageID;

        // As of this snapshot, like the list head below.
        private uint LastPageID => _mode == LockMode.Write ? _header.LastPageID :
            _lastPageID ?? (_lastPageID = this.ReadHeaderField(HeaderPage.P_LAST_PAGE_ID)).Value;

        private uint ReadHeaderField(int position)
        {
            var buffer = this.ReadCommittedPage(0, false, out _, out _, out _);
            try { return buffer.ReadUInt32(position); }
            finally { buffer.Release(); }
        }

        /// <summary>
        /// Head of the empty-page list as of this snapshot. Writers own the live header; readers
        /// read the header image at their version.
        /// </summary>
        internal uint FreeEmptyPageList =>
            _mode == LockMode.Write ? _header.FreeEmptyPageList : this.ReadHeaderField(HeaderPage.P_FREE_EMPTY_PAGE_ID);
    }
}
