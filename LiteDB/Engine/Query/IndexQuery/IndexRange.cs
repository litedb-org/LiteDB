using System;
using System.Collections.Generic;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Implement range operation - in asc or desc way - can be used as LT, LTE, GT, GTE too because support MinValue/MaxValue
    /// </summary>
    internal class IndexRange : Index
    {
        private readonly BsonValue _start;
        private readonly BsonValue _end;

        private readonly bool _startEquals;
        private readonly bool _endEquals;

        internal BsonValue Start => _start;
        internal BsonValue End => _end;
        internal bool StartEquals => _startEquals;
        internal bool EndEquals => _endEquals;

        public IndexRange(string name, BsonValue start, BsonValue end, bool startEquals, bool endEquals, int order)
            : base(name, order)
        {
            _start = start;
            _end = end;

            _startEquals = startEquals;
            _endEquals = endEquals;
        }

        internal bool HasCloserStart(IndexRange other, int order, Collation collation)
        {
            var start = order == Query.Ascending ? _start : _end;
            var previous = order == Query.Ascending ? other._start : other._end;
            var comparison = start.CompareTo(previous, collation);
            if (comparison != 0) return order == Query.Ascending ? comparison > 0 : comparison < 0;
            var inclusive = order == Query.Ascending ? _startEquals : _endEquals;
            var previousInclusive = order == Query.Ascending ? other._startEquals : other._endEquals;
            return !inclusive && previousInclusive;
        }

        /// <summary>
        /// Both ranges constrain the same scalar key, so the tighter start and the tighter end enforce them all
        /// </summary>
        internal IndexRange Intersect(IndexRange other, Collation collation)
        {
            var lower = this.HasCloserStart(other, Query.Ascending, collation) ? this : other;
            var upper = this.HasCloserStart(other, Query.Descending, collation) ? this : other;

            return new IndexRange(this.Name, lower._start, upper._end, lower._startEquals, upper._endEquals, this.Order);
        }

        public override uint GetCost(CollectionIndex index)
        {
            return 20;
        }

        /// <summary>
        /// Walk the range in one direction and keep only the next address, never a node, while the consumer changes the
        /// returned document. The passes of <see cref="Execute"/> return to a node that this document can own too.
        /// </summary>
        private IEnumerable<IndexNode> ExecuteForward(IndexService indexer, CollectionIndex index,
            BsonValue start, BsonValue end, bool startEquals, bool endEquals)
        {
            PageAddress next;

            if (startEquals)
            {
                // last node before all keys equal to start, or the head/tail
                var before = indexer.Find(index, start, true, -this.Order, skipEqual: true) ??
                    indexer.GetEdge(index, this.Order);

                next = before.GetNextPrev(0, this.Order);
            }
            else
            {
                next = indexer.Find(index, start, true, this.Order, skipEqual: true)?.Position ?? PageAddress.Empty;
            }

            bool IsPastEnd(BsonValue key)
            {
                var diff = key.CompareTo(end, indexer.Collation);

                return diff == this.Order || (diff == 0 && !endEquals);
            }

            var counter = 0ul;

            while (!next.IsEmpty)
            {
                indexer.CountStep(ref counter, index.Name);
                var node = indexer.GetNode(next);

                if (node.Key.IsMinValue || node.Key.IsMaxValue || IsPastEnd(node.Key)) yield break;

                next = indexer.GetFollowing(node, this.Order, IsPastEnd);
                yield return node;
                indexer.Safepoint();
            }
        }

        public override IEnumerable<IndexNode> Execute(IndexService indexer, CollectionIndex index)
        {
            // Validate before emitting duplicate start keys. BETWEEN can reach
            // this scan directly without passing through interval normalization.
            var boundsComparison = _start.CompareTo(_end, indexer.Collation);
            if (boundsComparison > 0 || (boundsComparison == 0 && (!_startEquals || !_endEquals)))
                yield break;

            // if order are desc, swap start/end values
            var start = this.Order == Query.Ascending ? _start : _end;
            var end = this.Order == Query.Ascending ? _end : _start;

            var startEquals = this.Order == Query.Ascending ? _startEquals : _endEquals;
            var endEquals = this.Order == Query.Ascending ? _endEquals : _startEquals;

            // the start loop below yields keys equal to start without looking at end
            var bounds = _start.CompareTo(_end, indexer.Collation);

            if (bounds > 0 || (bounds == 0 && !(_startEquals && _endEquals))) yield break;

            if (indexer.StepOverDocument)
            {
                foreach (var next in this.ExecuteForward(indexer, index, start, end, startEquals, endEquals)) yield return next;

                yield break;
            }

            // find first indexNode (or get from head/tail if Min/Max value)
            var first = 
                start.Type == BsonType.MinValue ? indexer.GetEdge(index, Query.Ascending) :
                start.Type == BsonType.MaxValue ? indexer.GetEdge(index, Query.Descending) :
                indexer.Find(index, start, true, this.Order, skipEqual: !startEquals);

            var node = first;
            var counter = 0ul;

            // if startsEquals, return all equals value from start linked list
            if (startEquals && node != null)
            {
                // going backward in same value list to get first value
                while (!node.GetNextPrev(0, -this.Order).IsEmpty && ((node = indexer.GetNode(node.GetNextPrev(0, -this.Order))).Key.CompareTo(start, indexer.Collation) == 0))
                {
                    if (node.Key.IsMinValue || node.Key.IsMaxValue) break;

                    indexer.CountStep(ref counter, index.Name);
                    yield return node;
                }

                node = first;
            }

            // returns (or not) equals start value
            while (node != null)
            {
                var diff = node.Key.CompareTo(start, indexer.Collation);

                // if current value are not equals start, go out this loop
                if (diff != 0) break;

                if (startEquals && !(node.Key.IsMinValue || node.Key.IsMaxValue))
                {
                    yield return node;
                }

                indexer.CountStep(ref counter, index.Name);
                node = indexer.GetNode(node.GetNextPrev(0, this.Order));
            }

            // navigate using next[0] do next node - if less or equals returns
            while (node != null)
            {
                var diff = node.Key.CompareTo(end, indexer.Collation);

                if (endEquals && diff == 0 && !(node.Key.IsMinValue || node.Key.IsMaxValue))
                {
                    yield return node;
                }
                else if (diff == -this.Order && !(node.Key.IsMinValue || node.Key.IsMaxValue))
                {
                    yield return node;
                }
                else
                {
                    break;
                }

                indexer.CountStep(ref counter, index.Name);
                node = indexer.GetNode(node.GetNextPrev(0, this.Order));
            }
        }

        // Only the unique primary key may use this mutation cursor. Keep addresses,
        // never borrowed nodes/pages, across deletion and transaction safepoints.
        internal IEnumerable<PageAddress> DeletePositions(IndexService indexer, CollectionIndex index)
        {
            if (index.Slot != 0) throw new InvalidOperationException("Delete range requires the primary key.");
            var node = _start.IsMinValue ? indexer.GetNode(index.Head) :
                indexer.Find(index, _start, true, Query.Ascending, skipEqual: !_startEquals);
            var position = node?.Position ?? PageAddress.Empty;
            node = null;
            while (!position.IsEmpty)
            {
                node = indexer.GetNode(position);
                if (node.Key.IsMaxValue) yield break;
                var comparison = node.Key.CompareTo(_end, indexer.Collation);
                if (comparison > 0 || (comparison == 0 && !_endEquals)) yield break;
                var next = node.GetNextPrev(0, Query.Ascending);
                var emit = !node.Key.IsMinValue;
                node = null;
                if (emit) yield return position;
                position = next;
            }
        }

        public override string ToString()
        {
            if (_start.IsMinValue && _endEquals == false)
            {
                return string.Format("INDEX SCAN({0} < {1})", this.Name, _end);
            }
            else if (_start.IsMinValue && _endEquals == true)
            {
                return string.Format("INDEX SCAN({0} <= {1})", this.Name, _end);
            }
            else if (_end.IsMaxValue && _startEquals == false)
            {
                return string.Format("INDEX SCAN({0} > {1})", this.Name, _start);
            }
            else if (_end.IsMaxValue && _startEquals == true)
            {
                return string.Format("INDEX SCAN({0} >= {1})", this.Name, _start);
            }
            else if (_startEquals && _endEquals)
            {
                return string.Format("INDEX RANGE SCAN({0} BETWEEN {1} AND {2})", this.Name, _start, _end);
            }
            else
            {
                return string.Format("INDEX RANGE SCAN({0} {1} {2} AND {0} {3} {4})",
                    this.Name, _startEquals ? ">=" : ">", _start, _endEquals ? "<=" : "<", _end);
            }
        }
    }
}
