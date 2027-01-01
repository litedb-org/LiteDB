using System;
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
        /// Whether pages can change between two reads of this snapshot, through writes of its own transaction.
        /// </summary>
        internal bool CanChange => _mode == LockMode.Write || _transPages.NewPages.Count > 0 || _transPages.DirtyPages.Count > 0;

        /// <summary>
        /// Head of the empty-page list as of this snapshot. Writers own the live header, also through the page
        /// view of a transaction that has added or written pages: it can have taken them from the list. Readers read
        /// the header image at their version.
        /// </summary>
        internal uint FreeEmptyPageList => this.CanChange ?
            _header.FreeEmptyPageList : this.ReadHeaderField(HeaderPage.P_FREE_EMPTY_PAGE_ID);

        /// <summary>
        /// Look at a page of any type without keeping it. A page that <see cref="GetPage{T}(uint, bool)"/> read as
        /// plain BasePage stays in the snapshot, where the next typed read of the transaction fails on it.
        /// </summary>
        internal T ViewPage<T>(uint pageID, Func<BasePage, T> view)
        {
            ENSURE(!_disposed, "the snapshot is disposed");

            if (pageID == 0) return view(_header);
            if (_localPages.TryGetValue(pageID, out var local)) return view(local);

            var page = this.ReadPage<BasePage>(pageID, out _, out _, out _);
            try { return view(page); }
            finally
            {
                if (_mode == LockMode.Write) _disk.Cache.DiscardPage(page.Buffer);
                else page.Buffer.Release();
            }
        }
    }
}
