using System.Linq;

namespace LiteDB.Engine
{
    internal partial class Snapshot
    {
        // Migration has no concurrent cursors. Keep empty pages in this index's
        // free list until its replacement keys are built, without making deleted
        // pages globally reusable inside an ordinary transaction.
        internal bool RetainEmptyIndexPages { get; set; }

        /// <summary>
        /// Indexes that shared a slot also shared their lists of free pages, because the slot of a node names the list
        /// of its page. Put each page into the list of the index that has the nodes on it now.
        /// </summary>
        internal void SortFreeIndexPages()
        {
            var owners = _collectionPage.GetCollectionIndexesSlots();

            foreach (var index in owners.Where(x => x?.IndexType == 0))
            {
                var next = index.FreeIndexPageList;
                ulong count = 0;
                while (next != uint.MaxValue)
                {
                    Constants.ENSURE(count++ < MaxItemsCount, "Loop in migration free index pages");
                    var page = this.GetPage<IndexPage>(next);
                    next = page.NextPageID;
                    if (page.ItemsCount == 0) continue;
                    var owner = IndexService.GetOwner(owners, page.GetIndexNode(page.GetUsedIndexs().First()));
                    if (owner != index)
                    {
                        this.RemoveFreeList(page, ref index.FreeIndexPageList);
                        this.AddFreeList(page, ref owner.FreeIndexPageList);
                    }
                    this.Safepoint();
                }
            }
        }

        internal void ReleaseEmptyIndexPages(CollectionIndex index)
        {
            RetainEmptyIndexPages = false;
            var next = index.FreeIndexPageList;
            ulong count = 0;
            while (next != uint.MaxValue)
            {
                Constants.ENSURE(count++ < MaxItemsCount, "Loop in migration free index pages");
                var page = this.GetPage<IndexPage>(next);
                next = page.NextPageID;
                if (page.ItemsCount == 0)
                {
                    this.RemoveFreeList(page, ref index.FreeIndexPageList);
                    this.DeletePage(page);
                }
                this.Safepoint();
            }
        }
    }
}
