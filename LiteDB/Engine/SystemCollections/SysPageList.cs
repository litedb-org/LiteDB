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

            var result = pageID != null ?
                this.GetList((uint)pageID.AsInt32, null, transaction, snapshot, collections) :
                this.GetAllList(transaction, snapshot, collections);

            foreach (var page in result)
            {
                yield return page;
            }
        }

        private IEnumerable<BsonDocument> GetAllList(TransactionService transaction, Snapshot snapshot, Dictionary<uint, string> collections)
        {
            // get empty page list, from the header as this snapshot sees it
            foreach (var page in this.GetList(snapshot.FreeEmptyPageList, null, transaction, snapshot, collections))
            {
                yield return page;
            }

            // get lists from data pages/index list
            foreach (var collection in collections)
            {
                var snap = transaction.CreateSnapshot(LockMode.Read, collection.Value, false);

                // dropped since the header was read
                if (snap.CollectionPage == null) continue;

                for (var slot = 0; slot < PAGE_FREE_LIST_SLOTS; slot++)
                {
                    var result = this.GetList(snap.CollectionPage.FreeDataPageList[slot], null, transaction, snap, collections);

                    foreach (var page in result)
                    {
                        yield return page;
                    }
                }

                var indexes = snap.CollectionPage.GetCollectionIndexes().ToArray();

                foreach (var index in indexes)
                {
                    var result = this.GetList(index.FreeIndexPageList, index.Name, transaction, snap, collections);

                    foreach (var page in result)
                    {
                        yield return page;
                    }

                }
            }
        }

        private IEnumerable<BsonDocument> GetList(uint pageID, string indexName, TransactionService transaction, Snapshot snapshot, Dictionary<uint, string> collections)
        {
            // A page this snapshot cannot see (a start page given by the caller) lists nothing.
            if (pageID == uint.MaxValue || !snapshot.HasPage(pageID)) yield break;

            var page = snapshot.GetPage<BasePage>(pageID);

            while (page != null)
            {
                collections.TryGetValue(page.ColID, out var collection);

                yield return new BsonDocument
                {
                    ["pageID"] = (int)page.PageID,
                    ["pageType"] = page.PageType.ToString(),
                    ["slot"] = (int)page.PageListSlot,
                    ["collection"] = collection,
                    ["index"] = indexName,
                    ["freeBytes"] = page.FreeBytes,
                    ["itemsCount"] = (int)page.ItemsCount
                };

                if (page.NextPageID == uint.MaxValue) break;

                transaction.Safepoint();

                page = snapshot.GetPage<BasePage>(page.NextPageID);
            }
        }
    }
}