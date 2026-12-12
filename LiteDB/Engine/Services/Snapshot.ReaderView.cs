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
        /// version, or in the data file. Pages past the data file's end without such a frame
        /// belong to commits this snapshot cannot see (or to unwritten reservations).
        /// </summary>
        internal bool HasPage(uint pageID)
        {
            if (pageID == 0) return true;
            if (pageID > _header.LastPageID) return false;
            if (_localPages.ContainsKey(pageID)) return true;
            if ((_mode == LockMode.Write || _collectionName == "$") && _transPages.DirtyPages.ContainsKey(pageID)) return true;
            if (pageID < _disk.GetFileLength(FileOrigin.Data) / PAGE_SIZE) return true;
            return _walIndex.GetPageIndex(pageID, _readVersion, out _) != long.MaxValue;
        }

        /// <summary>
        /// Head of the empty-page list as of this snapshot. Writers own the live header; readers
        /// read the header image at their version.
        /// </summary>
        internal uint FreeEmptyPageList
        {
            get
            {
                if (_mode == LockMode.Write) return _header.FreeEmptyPageList;
                var buffer = this.ReadCommittedPage(0, false, out _, out _, out _);
                try { return buffer.ReadUInt32(HeaderPage.P_FREE_EMPTY_PAGE_ID); }
                finally { buffer.Release(); }
            }
        }
    }
}
