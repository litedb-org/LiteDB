using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal class IndexLike : Index
    {
        private readonly string _startsWith;
        private readonly bool _equals;
        private readonly bool _testSqlLike;
        private readonly string _pattern;
        private readonly bool _usePrefixSeek;
        private readonly bool _useRangeSeek;
        private readonly BsonValue _upper;
        private readonly StringComparison _comparison;

        public IndexLike(string name, BsonValue value, int order, Collation collation)
            : base(name, order)
        {
            _pattern = value.AsString;
            _startsWith = _pattern.SqlLikeStartsWith(out _testSqlLike);
            // .NET sorts half a surrogate pair at the end of a text before every whole pair when it ignores case, so the
            // keys that continue it are not next to it: seek without it, SqlLike tests the rest.
            if (collation.SortOptions == CompareOptions.OrdinalIgnoreCase && _startsWith.Length > 0 && char.IsHighSurrogate(_startsWith[_startsWith.Length - 1]))
            {
                _startsWith = _startsWith.Substring(0, _startsWith.Length - 1);
            }
            _equals = _pattern == _startsWith;
            var isOrdinal = collation.SortOptions == CompareOptions.Ordinal || collation.SortOptions == CompareOptions.OrdinalIgnoreCase;
            // Linguistic sort order can interleave nonmatching prefixes; an early range exit loses matches.
            _usePrefixSeek = _startsWith.Length > 0 && isOrdinal;
            _useRangeSeek = !isOrdinal && LikePrefixRange.TryGetUpperBound(_startsWith, collation, out _upper);
            _comparison = collation.SortOptions == CompareOptions.Ordinal ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            // Preserve the matcher's UTF-16 character semantics even for supplementary case pairs.
            _testSqlLike |= collation.SortOptions == CompareOptions.OrdinalIgnoreCase;
        }

        public override uint GetCost(CollectionIndex index)
        {
            if (_usePrefixSeek || _useRangeSeek) return 10; // similar to equals non-unique

            return 100; // index full scan
        }

        public override IEnumerable<IndexNode> Execute(IndexService indexer, CollectionIndex index)
        {
            // if contains startsWith string, search using index Find
            // otherwise, use index full scan and test results
            return _usePrefixSeek ? this.ExecuteStartsWith(indexer, index) :
                _useRangeSeek ? this.ExecuteRange(indexer, index) :
                this.ExecuteLike(indexer, index);
        }

        /// <summary>
        /// Walk the keys in [_startsWith, _upper) in index order; the range only narrows, SqlLike still decides.
        /// </summary>
        private IEnumerable<IndexNode> ExecuteRange(IndexService indexer, CollectionIndex index)
        {
            var lower = new BsonValue(_startsWith);
            var node = this.FindRangeStart(indexer, index, this.Order == Query.Ascending ? lower : _upper);

            var counter = 0ul;

            while (node != null && !node.Key.IsMinValue && !node.Key.IsMaxValue)
            {
                indexer.CountStep(ref counter, index.Name);
                // read before yielding: a safepoint can release the page backing this node
                var next = node.GetNextPrev(0, this.Order);
                var isBelow = node.Key.CompareTo(lower, indexer.Collation) < 0;
                var isAbove = node.Key.CompareTo(_upper, indexer.Collation) >= 0;

                if (this.Order == Query.Ascending ? isAbove : isBelow) break;

                if (!isBelow && !isAbove && node.Key.IsString && node.DataBlock.IsEmpty == false &&
                    node.Key.AsString.SqlLike(_pattern, indexer.Collation))
                {
                    next = indexer.GetFollowing(node, this.Order);
                    yield return node;
                }

                indexer.Safepoint();
                node = indexer.GetNode(next);
            }
        }

        /// <summary>
        /// Find can land anywhere inside a run of equal keys: rewind to the run's first node in scan direction.
        /// </summary>
        private IndexNode FindRangeStart(IndexService indexer, CollectionIndex index, BsonValue start)
        {
            var node = indexer.Find(index, start, true, this.Order);

            var counter = 0ul;

            while (node != null)
            {
                indexer.CountStep(ref counter, index.Name);
                var previous = indexer.GetNode(node.GetNextPrev(0, -this.Order));

                if (previous == null || previous.Key.IsMinValue || previous.Key.IsMaxValue ||
                    previous.Key.CompareTo(start, indexer.Collation) != 0) break;

                node = previous;
            }

            return node;
        }

        /// <summary>
        /// Under an ordinal collation all keys that start with the prefix are neighbours. Walk them once, in index order.
        /// </summary>
        private IEnumerable<IndexNode> ExecuteStartsWith(IndexService indexer, CollectionIndex index)
        {
            var prefix = new BsonValue(_startsWith);

            // ascending: last node before the keys with the prefix, descending: the last of them (or the node before)
            var start = FindLast(indexer, index, key => key.CompareTo(prefix, indexer.Collation) < 0 ||
                (this.Order == Query.Descending && this.HasPrefix(key)));

            var next = this.Order == Query.Ascending ? start.GetNextPrev(0, Query.Ascending) : start.Position;

            var counter = 0ul;

            while (!next.IsEmpty)
            {
                indexer.CountStep(ref counter, index.Name);
                var node = indexer.GetNode(next);

                // head and tail have no string key
                if (!this.HasPrefix(node.Key)) yield break;

                // read before yielding: a safepoint can release the page backing this node
                next = node.GetNextPrev(0, this.Order);

                // must still test the rest of the pattern - only if there is more to test (avoid slow SqlLike test)
                if (!_testSqlLike || node.Key.AsString.SqlLike(_pattern, indexer.Collation))
                {
                    next = indexer.GetFollowing(node, this.Order);
                    yield return node;
                }

                indexer.Safepoint();
            }
        }

        /// <summary>
        /// Find the last node, in ascending order, whose key matches - or the head if none does.
        /// The condition must hold for all keys up to some position in the index and for none after it.
        /// </summary>
        private static IndexNode FindLast(IndexService indexer, CollectionIndex index, Func<BsonValue, bool> match)
        {
            var node = indexer.GetEdge(index, Query.Ascending);
            var counter = 0ul;

            for (int level = MAX_LEVEL_LENGTH - 1; level >= 0; level--)
            {
                var right = node.GetNextPrev((byte)level, Query.Ascending);

                while (!right.IsEmpty && right != index.Tail)
                {
                    ENSURE(counter++ < indexer.MaxTraversalItemsCount, "Detected loop in FindLast({0})", index.Name);

                    var rightNode = indexer.GetNode(right);

                    if (!match(rightNode.Key)) break; // go down one level

                    node = rightNode;
                    right = node.GetNextPrev((byte)level, Query.Ascending);
                }
            }

            return node;
        }

        private bool HasPrefix(BsonValue key) => key.IsString &&
            (_equals ? key.AsString.Equals(_pattern, _comparison) : key.AsString.StartsWith(_startsWith, _comparison));

        private IEnumerable<IndexNode> ExecuteLike(IndexService indexer, CollectionIndex index)
        {
            foreach (var node in indexer.FindAll(index, this.Order, key => key.IsString && key.AsString.SqlLike(_pattern, indexer.Collation)))
            {
                yield return node;

                indexer.Safepoint();
            }
        }

        public override string ToString()
        {
            return string.Format("{0}({1} LIKE \"{2}\")",
                _usePrefixSeek || _useRangeSeek ? "INDEX SEEK (+RANGE SCAN)" : "FULL INDEX SCAN",
                this.Name,
                _pattern);
        }
    }
}
