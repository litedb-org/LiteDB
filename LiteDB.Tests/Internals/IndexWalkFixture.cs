using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB.Engine;

namespace LiteDB.Internals
{
    /// <summary>
    /// One in-memory collection opened with a write snapshot, so a test can call the index service directly and
    /// damage the pages it reads. Nothing is committed.
    /// </summary>
    internal sealed class IndexWalkFixture : IDisposable
    {
        private readonly LiteEngine _engine;
        private readonly TransactionService _transaction;

        internal Snapshot Snapshot { get; }
        internal IndexService Indexer { get; }
        internal CollectionIndex Index { get; }

        internal IndexWalkFixture(IEnumerable<BsonValue> keys, bool unique = true, Collation collation = null, uint maxItems = 5000)
        {
            _engine = new LiteEngine(new EngineSettings
            {
                DataStream = new MemoryStream(),
                LogStream = new MemoryStream(),
                Collation = collation ?? Collation.Binary,
                TransactionPageLimit = 1
            });
            _engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            _engine.BeginTrans();
            _transaction = _engine.GetMonitor().GetThreadTransaction();

            this.Snapshot = _transaction.CreateSnapshot(LockMode.Write, "docs", false);
            this.Indexer = new IndexService(this.Snapshot, collation ?? Collation.Binary, maxItems);
            this.Index = this.Indexer.CreateIndex("walk", "$.walk", unique);

            foreach (var key in keys) this.Add(key);
        }

        internal IndexNode Add(BsonValue key) => this.Indexer.AddNode(this.Index, key, new PageAddress(1, 0), null);

        internal IndexNode Find(BsonValue value, bool sibling = false, int order = Query.Ascending, bool skipEqual = false) =>
            this.Indexer.Find(this.Index, value, sibling, order, skipEqual);

        internal IndexNode[] All(int order = Query.Ascending) => this.Indexer.FindAll(this.Index, order).ToArray();

        /// <summary>
        /// Get a node with this many levels. Levels are random, so add larger keys until there is one
        /// </summary>
        internal IndexNode WithLevels(int levels)
        {
            for (var key = 1000000; ; key++)
            {
                var node = this.All().FirstOrDefault(x => x.Levels == levels);
                if (node != null) return node;
                this.Add(key);
            }
        }

        /// <summary>
        /// Start with an index page that has room for a node. Without one, each add creates a page and the delete of
        /// that node frees it again. Node sizes are random, so the last add can leave the index in that state
        /// </summary>
        internal void EnsureRoom(BsonValue largerKey)
        {
            if (this.Index.FreeIndexPageList == uint.MaxValue) this.Add(largerKey);
            if (this.Index.FreeIndexPageList == uint.MaxValue) throw new InvalidOperationException("a new page must have room");
        }

        internal void Safepoint() => _transaction.Safepoint();

        internal IndexPage Page(PageAddress address) => this.Snapshot.GetPage<IndexPage>(address.PageID);

        /// <summary>
        /// Position of a stored node in its page, read from the page footer
        /// </summary>
        internal int Offset(PageAddress address) =>
            this.Page(address).Buffer.ReadUInt16(BasePage.CalcPositionAddr(address.Index));

        /// <summary>
        /// Overwrite bytes of a stored node
        /// </summary>
        internal void Damage(PageAddress address, int offset, params byte[] bytes) =>
            this.Page(address).Buffer.Write(bytes, this.Offset(address) + offset);

        public void Dispose()
        {
            _engine.Rollback();
            _engine.Dispose();
        }
    }
}
