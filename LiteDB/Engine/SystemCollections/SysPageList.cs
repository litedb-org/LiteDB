using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal class SysPageList : SystemCollection
    {
        private readonly HeaderPage _header;

        public SysPageList(HeaderPage header) : base("$page_list")
        {
            _header = header;
        }

        public override IEnumerable<BsonDocument> Input(BsonValue options, TransactionService transaction)
        {
            var pageID = GetOption(options, "pageID");

            var snapshot = transaction.CreateSnapshot(LockMode.Read, "$", false);

            var collections = _header.GetCollections().ToDictionary(x => x.Value, x => x.Key);

            // As in $dump, a page that the file does not have gives no rows
            if (pageID != null && (uint)pageID.AsInt32 > _header.LastPageID) yield break;

            var result = pageID != null ?
                this.GetList((uint)pageID.AsInt32, null, snapshot, collections, isLinked: false) :
                this.GetAllList(transaction, snapshot, collections);

            foreach (var page in result)
            {
                yield return page;
            }
        }

        private IEnumerable<BsonDocument> GetAllList(TransactionService transaction, Snapshot snapshot, Dictionary<uint, string> collections)
        {
            // get empty page list, from the header as this snapshot sees it
            foreach (var page in this.GetList(snapshot.FreeEmptyPageList, null, snapshot, collections, emptyOnly: true))
            {
                yield return page;
            }

            // get lists from data pages/index list
            foreach (var collection in collections)
            {
                var snap = transaction.CreateSnapshot(LockMode.Read, collection.Value, false);

                // dropped since the header was read, or created by a transaction this snapshot cannot see
                if (snap.CollectionPage == null) continue;

                for (var slot = 0; slot < PAGE_FREE_LIST_SLOTS; slot++)
                {
                    var result = this.GetList(snap.CollectionPage.FreeDataPageList[slot], null, snap, collections);

                    foreach (var page in result)
                    {
                        yield return page;
                    }
                }

                var indexes = snap.CollectionPage.GetCollectionIndexes().ToArray();

                foreach (var index in indexes)
                {
                    var result = this.GetList(index.FreeIndexPageList, index.Name, snap, collections);

                    foreach (var page in result)
                    {
                        yield return page;
                    }

                }
            }
        }

        private IEnumerable<BsonDocument> GetList(uint pageID, string indexName, Snapshot snapshot, Dictionary<uint, string> collections, bool emptyOnly = false, bool isLinked = true)
        {
            // The caller can ask for a page that no transaction wrote, but no list starts there
            if (!isLinked && snapshot.IsUnwrittenPage(pageID)) yield break;

            var visited = new HashSet<uint>();

            // A page this snapshot cannot see (a start page given by the caller) lists nothing.
            while (pageID != uint.MaxValue && snapshot.HasPage(pageID))
            {
                if (!visited.Add(pageID))
                {
                    // The caller's writes between two rows move pages to the head of a list
                    if (snapshot.CanChange) yield break;
                    ENSURE(false, "Detected loop in the page list at page {0}", pageID);
                }

                var (document, type, next) = snapshot.ViewPage(pageID, page =>
                {
                    collections.TryGetValue(page.ColID, out var collection);

                    return (new BsonDocument
                    {
                        ["pageID"] = (int)page.PageID,
                        ["pageType"] = page.PageType.ToString(),
                        ["slot"] = (int)page.PageListSlot,
                        ["collection"] = collection,
                        ["index"] = indexName,
                        ["freeBytes"] = page.FreeBytes,
                        ["itemsCount"] = (int)page.ItemsCount
                    }, page.PageType, page.NextPageID);
                });

                // Taken from the list since, by a transaction this snapshot reads the pages of.
                if (emptyOnly && type != PageType.Empty) yield break;

                yield return document;

                pageID = next;

                // Not a page that this snapshot cannot see: no transaction has it.
                ENSURE(pageID == uint.MaxValue || pageID <= _header.LastPageID, "page list links to a page behind the end of the data file");
            }
        }
    }
}