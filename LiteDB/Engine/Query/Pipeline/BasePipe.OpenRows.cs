using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    internal abstract partial class BasePipe
    {
        protected QueryPlan _plan;

        private Dictionary<string, (CollectionIndex, IndexService, IDocumentLookup)> _included;

        /// <summary>
        /// Set when the query reads a write snapshot and returns its rows one by one
        /// </summary>
        internal OpenRows OpenRows { get; set; }

        /// <summary>
        /// Load the documents of a result that is known already, but not loaded
        /// </summary>
        protected IEnumerable<BsonDocument> LoadSorted(IEnumerable<PageAddress> addresses)
        {
            if (this.OpenRows != null) return this.OpenRows.FollowAddresses(addresses, _lookup.Load, this.StillMatches, this.TestsIncluded);

            return Load();

            IEnumerable<BsonDocument> Load()
            {
                foreach (var address in addresses)
                {
                    yield return _lookup.Load(address);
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

        // a condition on an included document can change without a change of the row
        private bool TestsIncluded => _plan.IncludeBefore.Count > 0 && _plan.Where.Count > 0;

        // the node of a vector search is no index node: its key is the document
        private static PageAddress GetAddress(IndexNode node) => node.DataBlock.IsEmpty ? node.Key.AsDocument.RawId : node.DataBlock;

        /// <summary>
        /// Open an included collection. The whole query reads the same view of it, also when the transaction first writes
        /// to it later: a row is tested and returned with the same included document.
        /// </summary>
        private (CollectionIndex, IndexService, IDocumentLookup) OpenIncluded(string collection)
        {
            _included ??= new Dictionary<string, (CollectionIndex, IndexService, IDocumentLookup)>(StringComparer.OrdinalIgnoreCase);

            if (!_included.TryGetValue(collection, out var included))
            {
                var snapshot = _transaction.CreateSnapshot(LockMode.Read, collection, false);
                var data = new DataService(snapshot, _maxItemsCount);

                _included[collection] = included = (snapshot.CollectionPage?.PK,
                    new IndexService(snapshot, _pragmas.Collation, _maxItemsCount),
                    new DatafileLookup(data, _pragmas.UtcDate, null));
            }

            return included;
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
