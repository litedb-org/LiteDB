using System;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class Snapshot
    {
        // Called while holding the header lock so validation and consumption are atomic.
        private bool TryAllocateFreePage(out uint pageID, out PageBuffer buffer)
        {
            pageID = 0;
            buffer = null;

            // try get page from Empty free list
            if (_header.FreeEmptyPageList != uint.MaxValue &&
                _header.FreeEmptyPageList <= _header.LastPageID)
            {
                var free = this.GetFreePage(_header.FreeEmptyPageList);

                // A reserved page is still empty in the committed state. Only a circular list leads back to it.
                if (free == null)
                {
                    _header.FreeEmptyPageList = uint.MaxValue;
                }
                else if (free.PageType == PageType.Empty && free.GetType() == typeof(BasePage) &&
                    !_transPages.DirtyPages.ContainsKey(free.PageID) && !_header.Allocations.IsReserved(free.PageID))
                {
                    // Consume one verified page at a time. This keeps a valid
                    // prefix reusable without scanning the whole list on open.
                    _header.FreeEmptyPageList = free.NextPageID;
                    free.NextPageID = uint.MaxValue;
                    pageID = free.PageID;
                    buffer = free.Buffer;
                    // Some releases left the old content on a deleted page
                    buffer.Clear(PAGE_HEADER_SIZE, PAGE_SIZE - PAGE_HEADER_SIZE);
                    // The new page owns the buffer now; a circular list must not find the empty view again.
                    _localPages.Remove(pageID);
                }
                else
                {
                    // Legacy databases can point the tail at a live page, which this transaction can have emptied.
                    // Drop only the invalid suffix; never reuse that page.
                    _header.FreeEmptyPageList = uint.MaxValue;
                    this.ForgetUntypedPage(free);
                }
            }

            if (_header.FreeEmptyPageList > _header.LastPageID &&
                _header.FreeEmptyPageList != uint.MaxValue)
            {
                _header.FreeEmptyPageList = uint.MaxValue;
            }

            return pageID != 0;
        }

        /// <summary>
        /// Get the first page of the free list, or null when the header of a page from a converted file is damaged.
        /// It has no content to lose, so it only ends the list, as a live page does.
        /// </summary>
        private BasePage GetFreePage(uint pageID)
        {
            try
            {
                return this.GetPage<BasePage>(pageID, useLatestVersion: true);
            }
            catch (LiteException ex) when (pageID <= _disk.LegacyLastPageID &&
                (ex is PageChecksumException || ex.ErrorCode == LiteException.INVALID_DATAFILE_STATE))
            {
                return null;
            }
        }
    }
}
