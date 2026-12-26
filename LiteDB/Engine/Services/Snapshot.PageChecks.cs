using System.Collections.Generic;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class Snapshot
    {
        /// <summary>A link of a damaged file can lead to a page of another type.</summary>
        private static T ExpectPage<T>(BasePage page) where T : BasePage
        {
            if (page is T expected) return expected;

            throw LiteException.InvalidDatafileState($"page {page.PageID} is a {page.PageType} page, but a link expects a {typeof(T).Name}");
        }

        /// <summary>
        /// Every release stores in each page its own ID and the collection it belongs to. Following a damaged link into
        /// another collection would let a change of this one damage that one. Untyped reads tolerate legacy free pages.
        /// </summary>
        private void EnsureOwnPage<T>(T page, uint pageID) where T : BasePage
        {
            if (typeof(T) == typeof(BasePage)) return;

            if (page.PageID != pageID) ENSURE(false, "page {0} stores page ID {1}", pageID, page.PageID);

            // Legacy pages leave this byte empty. After the conversion it would read as a failed checksum for good.
            if (!_disk.ChecksumsEnabled && page.Buffer[BasePage.P_PAGE_FORMAT] != PageChecksum.Legacy)
            {
                ENSURE(false, "legacy page {0} has page format {1}", pageID, page.Buffer[BasePage.P_PAGE_FORMAT]);
            }

            if (_collectionPage != null && typeof(T) != typeof(CollectionPage) && page.ColID != _collectionPage.PageID)
            {
                ENSURE(false, "page {0} belongs to collection page {1}, but a link of collection page {2} leads to it", pageID, page.ColID, _collectionPage.PageID);
            }
        }

        /// <summary>No version of this page exists: it is blank or missing in the data file and not in the log.</summary>
        internal bool IsUnwrittenPage(uint pageID) =>
            !_transPages.DirtyPages.ContainsKey(pageID) &&
            _walIndex.GetPageIndex(pageID, _readVersion, out _) == long.MaxValue &&
            _disk.IsBlankDataPage(pageID);

        /// <summary>
        /// Move a page of a dropped collection to the deleted pages of this transaction. A page can be reclaimed only
        /// once, so a circular page list ends here.
        /// </summary>
        private void ReclaimPage(BasePage page, PageType expected)
        {
            if (page.PageType != expected) ENSURE(false, "dropping a collection reached page {0} as a {1} page, but it is {2}", page.PageID, expected, page.PageType);

            // mark page as delete and fix deleted page list
            page.MarkAsEmtpy();

            page.NextPageID = _transPages.FirstDeletedPageID;
            _transPages.FirstDeletedPageID = page.PageID;

            _transPages.DeletedPages++;
        }

        /// <summary>
        /// Drop the unchanged view of a page that was loaded without its type, by $page_list or by the free page list
        /// when it led to a live page: a link of this collection must read it with its own type. Returns false for
        /// every other page.
        /// </summary>
        private bool ForgetUntypedPage(BasePage page)
        {
            if (page.GetType() != typeof(BasePage) || page.IsDirty || !_localPages.Remove(page.PageID)) return false;

            if (_mode == LockMode.Write) _disk.Cache.DiscardPage(page.Buffer);
            else page.Buffer.Release();

            return true;
        }

        /// <summary>
        /// The pages of this range that can exist: those of the data file, and any other in the log. The header can count
        /// many more, and a damaged one billions.
        /// </summary>
        internal IEnumerable<uint> GetStoredPages(uint first, uint last)
        {
            var end = (ulong)_disk.GetFileLength(FileOrigin.Data) / PAGE_SIZE;

            for (var pageID = first; pageID <= last && pageID < end; pageID++) yield return pageID;

            var logged = new SortedSet<uint>(_walIndex.GetPageIDs());
            logged.UnionWith(_transPages.DirtyPages.Keys);

            foreach (var pageID in logged)
            {
                if (pageID >= end && pageID >= first && pageID <= last) yield return pageID;
            }
        }

        /// <summary>
        /// Links of a legacy file are not protected, but every node also has the opposite link.
        /// </summary>
        internal bool HasUnprotectedLinks => !_disk.ChecksumsEnabled;
    }
}
