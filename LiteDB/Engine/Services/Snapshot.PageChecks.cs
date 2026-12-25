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
        /// The free page list led to a live page, which is not reused. Drop the untyped view that only this check
        /// loaded: a later link of this collection to the same page must read it with its own type.
        /// </summary>
        private void ForgetUntypedPage(BasePage page)
        {
            if (page.GetType() != typeof(BasePage) || !_localPages.Remove(page.PageID)) return;

            if (_mode == LockMode.Write) _disk.Cache.DiscardPage(page.Buffer);
            else page.Buffer.Release();
        }
    }
}
