using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    internal abstract partial class BasePipe
    {
        protected QueryPlan _plan;

        // included collections, with their count of changes when the query first read them
        private Dictionary<string, (Snapshot Snapshot, int Changes)> _included;

        /// <summary>
        /// Set when the query reads a write snapshot and returns its rows one by one
        /// </summary>
        internal OpenRows OpenRows { get; set; }

        /// <summary>
        /// Load the rows of a result that is known already, but not loaded. What the query returns for a document can be a
        /// mapped row instead.
        /// </summary>
        protected IEnumerable<BsonDocument> LoadSorted(IEnumerable<PageAddress> rawIds, Func<PageAddress, BsonDocument> load)
        {
            // a RawId of an index-only query is an index node, which another change can delete: follow it like a scan
            if (this.OpenRows != null && !(_lookup is IndexLookup))
                return this.OpenRows.FollowAddresses(rawIds, load, this.StillMatches, this.IncludedChanged);

            var rows = rawIds.Where(x => !this.IncludedChanged() || this.StillMatches(this.GetDataBlock(x)));

            if (this.OpenRows != null)
                return this.OpenRows.Follow(rows, this.GetDataBlock, load, this.LoadDataBlock, this.StillMatches, this.IncludedChanged);

            return Load();

            IEnumerable<BsonDocument> Load()
            {
                foreach (var rawId in rows)
                {
                    yield return load(rawId);
                    _transaction.Safepoint();
                }
            }
        }

        protected IEnumerable<BsonDocument> FollowNodes(IEnumerable<IndexNode> nodes) => this.OpenRows == null ?
            this.LoadDocument(nodes) :
            this.OpenRows.Follow(nodes, GetAddress, _lookup.Load, this.LoadDataBlock, this.StillMatches, this.IncludedChanged);

        /// <summary>
        /// Load what the query returns for each node, which is a mapped row and not a document for a generated collection
        /// </summary>
        protected IEnumerable<BsonDocument> FollowResults(IEnumerable<IndexNode> nodes, DatafileLookup lookup) => this.OpenRows == null ?
            this.LoadResults(nodes, lookup) :
            this.OpenRows.Follow(nodes, GetAddress, node => lookup.LoadResult(node.DataBlock), lookup.LoadResult, this.StillMatches, this.IncludedChanged);

        protected IEnumerable<PageAddress> FollowAddresses(IEnumerable<IndexNode> nodes) => this.OpenRows == null ?
            nodes.Select(x => x.DataBlock) :
            this.OpenRows.Follow(nodes, GetAddress, GetAddress, x => x, this.StillMatches, this.IncludedChanged);

        /// <summary>
        /// Return mapped rows that were filtered. A lookup reuses its row, so rows that are read ahead are loaded again.
        /// </summary>
        protected IEnumerable<BsonDocument> FollowMappedRows(IEnumerable<BsonDocument> rows, DatafileLookup lookup) => this.OpenRows == null ?
            rows :
            this.OpenRows.Follow(rows, x => x.RawId, x => x, lookup.LoadResult, this.StillMatches, this.IncludedChanged);

        protected IEnumerable<BsonDocument> FollowDocuments(IEnumerable<BsonDocument> documents) => this.OpenRows == null ?
            documents :
            this.OpenRows.Follow(documents, x => this.GetDataBlock(x.RawId), x => x, address => this.LoadIncluded(address).Single(), this.StillMatches, this.IncludedChanged);

        /// <summary>
        /// True once an included document may differ from the one the conditions saw, without a change of the row itself
        /// </summary>
        private bool IncludedChanged()
        {
            if (_included == null) return false;

            foreach (var included in _included.Values)
            {
                if (included.Snapshot.Changes != included.Changes) return true;
            }

            return false;
        }

        // the node of a vector search is no index node: its key is the document
        private static PageAddress GetAddress(IndexNode node) => node.DataBlock.IsEmpty ? node.Key.AsDocument.RawId : node.DataBlock;

        private PageAddress GetDataBlock(PageAddress rawId) => _lookup is IndexLookup keys ? keys.GetDataBlock(rawId) : rawId;

        private BsonDocument LoadDataBlock(PageAddress address) => _lookup is IndexLookup keys ? keys.LoadKey(address) : _lookup.Load(address);

        /// <summary>
        /// Get the snapshot of an included collection. A query that tests or sorts by included documents keeps the one it
        /// read first, also when the transaction first writes to that collection later: a row is tested and returned with
        /// the same included document. Other queries see that write once they come back to the collection.
        /// </summary>
        private Snapshot OpenIncluded(string collection)
        {
            if (_plan.IncludeBefore.Count == 0) return _transaction.CreateSnapshot(LockMode.Read, collection, false);

            _included ??= new Dictionary<string, (Snapshot, int)>(StringComparer.OrdinalIgnoreCase);

            if (!_included.TryGetValue(collection, out var included))
            {
                var snapshot = _transaction.CreateSnapshot(LockMode.Read, collection, false);

                _included[collection] = included = (snapshot, snapshot.Changes);
            }

            return included.Snapshot;
        }

        private IEnumerable<BsonDocument> LoadIncluded(PageAddress address)
        {
            IEnumerable<BsonDocument> source = new[] { this.LoadDataBlock(address) };

            foreach (var path in _plan.IncludeBefore) source = this.Include(source, path);

            return source;
        }

        /// <summary>
        /// Test a document that may have changed after the query selected it. OpenRows tests the conditions of the index.
        /// </summary>
        private bool StillMatches(PageAddress address)
        {
            if (_plan.Index is VectorIndexQuery vector && !vector.IsNear(address)) return false;

            if (_plan.Filters.Count == 0) return true;

            var source = this.LoadIncluded(address);

            foreach (var expr in _plan.Filters) source = this.Filter(source, expr);

            return source.Any();
        }
    }
}
