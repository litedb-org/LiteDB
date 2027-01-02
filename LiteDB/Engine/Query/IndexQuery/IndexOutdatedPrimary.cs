using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// _id = value, or _id IN values, in a file whose primary key can hold wrong date keys: finds every document with
    /// such an _id under any key. The condition stays a filter
    /// </summary>
    internal sealed class IndexOutdatedPrimary : IndexIn
    {
        private readonly Snapshot _snapshot;
        private readonly IndexDateKeys _dateKeys;

        public IndexOutdatedPrimary(string name, BsonArray values, Snapshot snapshot, IndexDateKeys dateKeys)
            : base(name, values, Query.Ascending)
        {
            _snapshot = snapshot;
            _dateKeys = dateKeys;
        }

        public override IEnumerable<IndexNode> Execute(IndexService indexer, CollectionIndex index)
        {
            foreach (var value in new SortedSet<BsonValue>(this.Values.Where(x => !x.IsMinValue && !x.IsMaxValue), indexer.Collation))
            {
                foreach (var position in _dateKeys.FindAllPrimary(_snapshot, indexer, value)) yield return indexer.GetNode(position);
                indexer.Safepoint();
            }
        }
    }
}
