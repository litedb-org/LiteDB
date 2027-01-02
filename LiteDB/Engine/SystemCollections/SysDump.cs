using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal class SysDump : SystemCollection
    {
        private readonly HeaderPage _header;
        private readonly TransactionMonitor _monitor;

        public SysDump(HeaderPage header, TransactionMonitor monitor) : base("$dump")
        {
            _header = header;
            _monitor = monitor;
        }

        public override IEnumerable<BsonDocument> Input(BsonValue options)
        {
            var pageID = GetOption(options, "pageID");

            return this.DumpPages(pageID == null ? null : (uint?)pageID.AsInt32);
        }

        /// <summary>
        /// The header counts pages that no writer has stored yet: those of a running transaction, or of one that a crash
        /// ended. Nothing links to them, so they are not damage.
        /// </summary>
        internal static BasePage GetPage(Snapshot snapshot, uint pageID, out FileOrigin origin, out long position, out int walVersion)
        {
            try
            {
                return snapshot.GetPage<BasePage>(pageID, out origin, out position, out walVersion);
            }
            catch (LiteException) when (snapshot.IsUnwrittenPage(pageID))
            {
                origin = FileOrigin.None;
                position = 0;
                walVersion = 0;

                return null;
            }
        }

        private IEnumerable<BsonDocument> DumpPages(uint? pageID)
        {
            var collections = _header.GetCollections().ToDictionary(x => x.Value, x => x.Key);

            // get any transaction from current thread ID
            var transaction = _monitor.GetThreadTransaction();

            var snapshot = transaction.CreateSnapshot(LockMode.Read, "$", false);

            var start = pageID.HasValue ? pageID.Value : 0;
            var end = pageID.HasValue ? pageID.Value : _header.LastPageID;

            foreach (var i in snapshot.GetStoredPages(start, Math.Min(end, _header.LastPageID)))
            {
                // The live LastPageID can name pages of commits this snapshot cannot see.
                if (!snapshot.HasPage(i)) continue;

                var page = GetPage(snapshot, i, out var origin, out var position, out var walVersion);

                if (page == null) continue;

                var doc = new BsonDocument
                {
                    ["pageID"] = (int)page.PageID,
                    ["pageType"] = page.PageType.ToString(),
                    ["_position"] = position,
                    ["_origin"] = origin.ToString(),
                    ["_version"] = walVersion,
                    ["prevPageID"] = (int)page.PrevPageID,
                    ["nextPageID"] = (int)page.NextPageID,
                    ["slot"] = (int)page.PageListSlot,
                    ["collection"] = collections.GetOrDefault(page.ColID, "-"),
                    ["itemsCount"] = (int)page.ItemsCount,
                    ["freeBytes"] = page.FreeBytes,
                    ["usedBytes"] = (int)page.UsedBytes,
                    ["fragmentedBytes"] = (int)page.FragmentedBytes,
                    ["nextFreePosition"] = (int)page.NextFreePosition,
                    ["highestIndex"] = (int)page.HighestIndex
                };

                if (page.PageType == PageType.Collection)
                {
                    var collectionPage = new CollectionPage(page.Buffer);
                    doc["dataPageList"] = new BsonArray(collectionPage.FreeDataPageList.Select(x => new BsonValue((int)x)));
                    doc["indexes"] = new BsonArray(collectionPage.GetCollectionIndexes().Select(x => new BsonDocument
                    {
                        ["slot"] = (int)x.Slot,
                        ["empty"] = x.IsEmpty,
                        ["indexType"] = (int)x.IndexType,
                        ["name"] = x.Name,
                        ["expression"] = x.Expression,
                        ["unique"] = x.Unique,
                        ["head"] = x.Head.ToBsonValue(),
                        ["tail"] = x.Tail.ToBsonValue(),
                        ["freeIndexPageList"] = (int)x.FreeIndexPageList,                        
                    }));
                }

                if (pageID.HasValue) doc["buffer"] = page.Buffer.ToArray();

                yield return doc;

                transaction.Safepoint();
            }
        }
    }
}