using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// Files before revision 3 can hold wrong date keys in indexes on member paths, and in the primary key:
    /// DateTime.MinValue and MaxValue were local times of the machine that wrote them, and EnsureIndex of 6.0
    /// prereleases took keys from local times, which mix the passes of a repeated hour up. Right keys can be in a wrong
    /// order, because the same prereleases compared dates inside documents and arrays, and MaxValue, as local times.
    /// This finds such indexes while the file still waits for the correction, and documents by an _id under a wrong key.
    /// </summary>
    internal class IndexDateKeys
    {
        private static readonly DateTime _low = new DateTime(1, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime _high = new DateTime(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc);

        private sealed class State
        {
            public State(Collation collation)
            {
                this.WrongKeys = new SortedDictionary<BsonValue, List<BsonValue>>(collation);
                this.Repeated = new SortedSet<BsonValue>(collation);
            }

            /// <summary>All keys belong to their documents and are in order</summary>
            public bool IsCurrent;

            public bool InOrder;

            /// <summary>For a primary key that could not be read to its end: nobody knows its wrong keys</summary>
            public bool IsDamaged;

            /// <summary>For the primary key: the wrong keys of an _id</summary>
            public readonly SortedDictionary<BsonValue, List<BsonValue>> WrongKeys;

            /// <summary>For a primary key in a wrong order: every _id that several documents have</summary>
            public readonly SortedSet<BsonValue> Repeated;
        }

        // By the head node, which an index keeps when its collection gets another name. An answer counts for every snapshot:
        // this engine writes only right keys, and Examine runs before it removes the first wrong one. A new index can take over
        // the head of a dropped one and its answer: that costs time, but no documents. Only a primary key has the complete
        // answer that FindPrimary needs, so it never takes over the one of another index.
        private readonly ConcurrentDictionary<(PageAddress Head, bool Primary), State> _states = new ConcurrentDictionary<(PageAddress Head, bool Primary), State>();
        private readonly EnginePragmas _pragmas;

        public IndexDateKeys(EnginePragmas pragmas)
        {
            _pragmas = pragmas;
        }

        /// <summary>
        /// The key is, or contains, a date
        /// </summary>
        internal static bool HasDate(BsonValue key)
        {
            if (key.IsDateTime) return true;
            if (!key.IsDocument && !key.IsArray) return false;

            // the _id of a caller can have any depth
            var walk = new ContainerWalk(key);
            do
            {
                while (walk.Next(out _, out var value))
                {
                    if (value.IsDateTime) return true;
                    if (value.IsDocument || value.IsArray) walk.Enter(value);
                }
            }
            while (walk.Leave());

            return false;
        }

        /// <summary>
        /// Walks the index. A seek can miss keys if this is false. Equal keys in a unique index are a fault too
        /// </summary>
        internal static bool IsInOrder(Snapshot snapshot, IndexService indexer, CollectionIndex index, Collation collation)
        {
            BsonValue previous = null;
            foreach (var node in indexer.FindAll(index, Query.Ascending))
            {
                var key = node.Key;
                if (previous != null && previous.CompareTo(key, collation) > (index.Unique ? -1 : 0)) return false;
                previous = key;
                snapshot.Safepoint();
            }
            return true;
        }

        /// <summary>
        /// Two seeks: the index has dates, or documents or arrays that can contain them
        /// </summary>
        internal static bool MayHaveDates(IndexService indexer, CollectionIndex index)
        {
            var date = indexer.Find(index, DateTime.MinValue, true, Query.Ascending)?.Key;
            if (date?.IsDateTime == true) return true;

            var container = indexer.Find(index, new BsonDocument(), true, Query.Ascending)?.Key;
            return container != null && (container.IsDocument || container.IsArray);
        }

        /// <summary>
        /// Queries can use this index on a member path. Reads the documents behind its dates once
        /// </summary>
        internal bool IsCurrent(Snapshot snapshot, CollectionIndex index) =>
            _pragmas.ComputedKeysCurrent || this.GetState(snapshot, index).IsCurrent;

        /// <summary>
        /// Must run before a transaction removes keys of the collection: afterwards a rollback or an older snapshot could
        /// bring wrong keys back that nobody saw
        /// </summary>
        internal void Examine(Snapshot snapshot)
        {
            if (_pragmas.ComputedKeysCurrent || snapshot.CollectionPage == null) return;

            foreach (var index in snapshot.CollectionPage.GetCollectionIndexes()
                .Where(x => x.IndexType == 0 && IndexExpressionIdentity.IsMemberPath(x.BsonExpr)).ToArray())
            {
                this.GetState(snapshot, index);
            }
        }

        private State GetState(Snapshot snapshot, CollectionIndex index)
        {
            var key = (index.Head, index.Name == "_id");
            return _states.TryGetValue(key, out var state) ? state : _states.GetOrAdd(key, this.Check(snapshot, index));
        }

        private State Check(Snapshot snapshot, CollectionIndex index)
        {
            var primary = index.Name == "_id";
            var state = new State(_pragmas.Collation) { IsCurrent = true, InOrder = true };
            var indexer = new IndexService(snapshot, _pragmas.Collation, snapshot.MaxItemsCount);
            try
            {
                if (!MayHaveDates(indexer, index)) return state;

                state.IsCurrent = state.InOrder = IsInOrder(snapshot, indexer, index, _pragmas.Collation);
                if (!state.IsCurrent && !primary) return state;

                var seen = state.InOrder ? null : new SortedSet<BsonValue>(_pragmas.Collation);

                var data = new DataService(snapshot, snapshot.MaxItemsCount);
                foreach (var node in indexer.FindAll(index, Query.Ascending, HasDate))
                {
                    // a damaged document cannot be found by any index
                    var key = node.Key;
                    var document = TryReadDocument(data, node.DataBlock);
                    if (document != null && seen?.Add(document["_id"]) == false) state.Repeated.Add(document["_id"]);
                    if (document != null && !index.BsonExpr.GetIndexKeys(document, _pragmas.Collation)
                        .Any(x => x.CompareTo(key, _pragmas.Collation) == 0))
                    {
                        state.IsCurrent = false;
                        if (!primary) return state;
                        if (!state.WrongKeys.TryGetValue(document["_id"], out var keys)) state.WrongKeys[document["_id"]] = keys = new List<BsonValue>();
                        keys.Add(key);
                    }
                    snapshot.Safepoint();
                }
                return state;
            }
            catch (Exception ex) when (IsDamage(ex))
            {
                // Damaged: queries that can do without this index must not fail because of it. None can do without the
                // primary key, which then serves as it is.
                return new State(_pragmas.Collation) { IsCurrent = primary, IsDamaged = primary };
            }
        }

        /// <summary>
        /// Finds a document by _id, also under a wrong key.
        /// </summary>
        /// <param name="predicate">Chooses among documents that have the same _id because their keys differed</param>
        /// <param name="single">Refuse to choose among such documents</param>
        internal IndexNode FindPrimary(Snapshot snapshot, IndexService indexer, BsonValue id, BsonExpression predicate = null, bool single = false)
        {
            var pk = snapshot.CollectionPage.PK;
            var state = _pragmas.ComputedKeysCurrent || !HasDate(id) ? null : this.GetState(snapshot, pk);
            if (state == null || state.IsCurrent) return indexer.Find(pk, id, false, Query.Ascending);

            var found = this.FindAllPrimary(snapshot, indexer, id);
            if (found.Count > 1 && single) throw LiteException.IndexDuplicateKey("_id", id);
            var chosen = found.Count > 1 && predicate != null
                ? found.Where(x => this.Matches(predicate, new DataService(snapshot, snapshot.MaxItemsCount), indexer.GetNode(x).DataBlock)).Take(1)
                : found.Take(1);
            return chosen.Select(indexer.GetNode).FirstOrDefault();
        }

        /// <summary>
        /// The primary key itself finds a duplicate only under its right key
        /// </summary>
        internal void EnsureNewId(Snapshot snapshot, IndexService indexer, BsonValue id)
        {
            if (_pragmas.ComputedKeysCurrent) return;
            if (this.FindPrimary(snapshot, indexer, id) != null) throw LiteException.IndexDuplicateKey("_id", id);
            if (!HasDate(id)) return;

            var pk = snapshot.CollectionPage.PK;
            var state = this.GetState(snapshot, pk);
            if (!state.IsDamaged) return;

            // It can be the state of a dropped primary key that began on the same page
            var current = this.Check(snapshot, pk);
            if (current.IsDamaged) throw LiteException.UncheckedDateId(snapshot.CollectionName);
            _states.TryUpdate((pk.Head, true), current, state);
            if (this.FindPrimary(snapshot, indexer, id) != null) throw LiteException.IndexDuplicateKey("_id", id);
        }

        /// <summary>
        /// Every document with this _id, in an outdated primary key
        /// </summary>
        internal List<PageAddress> FindAllPrimary(Snapshot snapshot, IndexService indexer, BsonValue id)
        {
            var pk = snapshot.CollectionPage.PK;
            var state = this.GetState(snapshot, pk);
            var keys = new List<BsonValue> { id };
            if (state.WrongKeys.TryGetValue(id, out var wrong)) keys.AddRange(wrong);

            var data = new DataService(snapshot, snapshot.MaxItemsCount);

            // the key can be a wrong one of another document
            bool HasId(PageAddress position)
            {
                var document = TryReadDocument(data, indexer.GetNode(position).DataBlock);
                return document == null || document["_id"].CompareTo(id, _pragmas.Collation) == 0;
            }

            var found = Seek(indexer, pk, keys).Where(HasId).ToList();

            // Seeks can miss keys in a wrong order. Dates themselves are in order except within a day of an end of the range.
            var reliable = state.InOrder || !HasDate(id) || keys.All(x => x.IsDateTime && x.UtcInstant >= _low && x.UtcInstant < _high);
            if (state.Repeated.Contains(id) || !reliable && found.Count == 0)
                found = this.Walk(snapshot, indexer, pk, keys).Where(HasId).ToList();

            return found;
        }

        private static IEnumerable<PageAddress> Seek(IndexService indexer, CollectionIndex pk, List<BsonValue> keys) =>
            keys.Select(x => indexer.Find(pk, x, false, Query.Ascending)).Where(x => x != null).Select(x => x.Position);

        private List<PageAddress> Walk(Snapshot snapshot, IndexService indexer, CollectionIndex pk, List<BsonValue> keys)
        {
            var positions = new List<PageAddress>();
            foreach (var node in indexer.FindAll(pk, Query.Ascending, x => keys.Any(k => k.CompareTo(x, _pragmas.Collation) == 0)))
            {
                positions.Add(node.Position);
                snapshot.Safepoint();
            }
            return positions;
        }

        private bool Matches(BsonExpression predicate, DataService data, PageAddress block)
        {
            var document = TryReadDocument(data, block, _pragmas.UtcDate);
            if (document == null) return false;
            try
            {
                var result = predicate.ExecuteScalar(document, _pragmas.Collation);
                return result.IsBoolean && result.AsBoolean;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                // The query did not evaluate this condition for a document that it left out before.
                return false;
            }
        }

        // Damaged contents make the decoder fail in many ways.
        private static bool IsDamage(Exception ex) => !(ex is OutOfMemoryException || ex is IOException);

        private static BsonDocument TryReadDocument(DataService data, PageAddress block, bool utcDate = true)
        {
            try
            {
                using (var reader = data.OpenReader(block, utcDate))
                    return data.ReadDocument(reader, null, utcDate, block).GetValue();
            }
            catch (Exception ex) when (IsDamage(ex))
            {
                return null;
            }
        }
    }
}
