using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    internal abstract partial class BasePipe
    {
        protected QueryPlan _plan;

        private Dictionary<string, Snapshot> _included;

        /// <summary>
        /// Set when the query reads a write snapshot and returns its rows one by one
        /// </summary>
        internal OpenRows OpenRows { get; set; }

        /// <summary>
        /// Load the documents of a result that is known already, but not loaded
        /// </summary>
        protected IEnumerable<BsonDocument> LoadSorted(IEnumerable<PageAddress> addresses)
        {
            if (this.OpenRows != null) return this.OpenRows.FollowAddresses(addresses, _lookup.Load, this.StillMatches, this.TestsIncluded());

            return Load();

            IEnumerable<BsonDocument> Load()
            {
                var matchAll = this.TestsIncluded();

                foreach (var address in addresses)
                {
                    if (!matchAll || this.StillMatches(address)) yield return _lookup.Load(address);
                    _transaction.Safepoint();
                }
            }
        }

        protected IEnumerable<BsonDocument> FollowNodes(IEnumerable<IndexNode> nodes) => this.OpenRows == null ?
            this.LoadDocument(nodes) :
            this.OpenRows.Follow(nodes, GetAddress, _lookup.Load, _lookup.Load, this.StillMatches, this.TestsIncluded);

        protected IEnumerable<PageAddress> FollowAddresses(IEnumerable<IndexNode> nodes) => this.OpenRows == null ?
            nodes.Select(x => x.DataBlock) :
            this.OpenRows.Follow(nodes, GetAddress, GetAddress, x => x, this.StillMatches, this.TestsIncluded);

        protected IEnumerable<BsonDocument> FollowDocuments(IEnumerable<BsonDocument> documents) => this.OpenRows == null ?
            documents :
            this.OpenRows.Follow(documents, x => x.RawId, x => x, address => this.LoadIncluded(address).Single(), this.StillMatches, this.TestsIncluded);

        // an included document can change without a change of the row, but only in a write snapshot
        private bool TestsIncluded() => _included != null && _plan.Where.Count > 0 && _included.Values.Any(x => x.Mode == LockMode.Write);

        // the node of a vector search is no index node: its key is the document
        private static PageAddress GetAddress(IndexNode node) => node.DataBlock.IsEmpty ? node.Key.AsDocument.RawId : node.DataBlock;

        /// <summary>
        /// Get the snapshot of an included collection. A query that tests or sorts by included documents keeps the one it
        /// read first, also when the transaction first writes to that collection later: a row is tested and returned with
        /// the same included document. Other queries see that write once they come back to the collection.
        /// </summary>
        private Snapshot OpenIncluded(string collection)
        {
            if (_plan.IncludeBefore.Count == 0) return _transaction.CreateSnapshot(LockMode.Read, collection, false);

            _included ??= new Dictionary<string, Snapshot>(StringComparer.OrdinalIgnoreCase);

            if (!_included.TryGetValue(collection, out var snapshot))
            {
                _included[collection] = snapshot = _transaction.CreateSnapshot(LockMode.Read, collection, false);
            }

            return snapshot;
        }

        private IEnumerable<BsonDocument> LoadIncluded(PageAddress address)
        {
            IEnumerable<BsonDocument> source = new[] { _lookup.Load(address) };

            foreach (var path in _plan.IncludeBefore) source = this.Include(source, path);

            return source;
        }

        /// <summary>
        /// Test a document that was changed after the query selected it. The index and the sorter read its old content.
        /// </summary>
        private bool StillMatches(PageAddress address)
        {
            if (_plan.Index is VectorIndexQuery vector && !vector.IsNear(address)) return false;

            if (_plan.Where.Count == 0) return true;

            var source = this.LoadIncluded(address);

            foreach (var expr in _plan.Where) source = this.Filter(source, expr);

            return source.Any();
        }
    }
}
