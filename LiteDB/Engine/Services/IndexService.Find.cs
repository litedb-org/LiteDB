using System;
using System.Collections.Generic;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class IndexService
    {
        /// <summary>
        /// Return all index nodes from an index, or only those whose key matches
        /// </summary>
        public IEnumerable<IndexNode> FindAll(CollectionIndex index, int order, Func<BsonValue, bool> match = null)
        {
            var cur = this.GetEdge(index, order);
            var next = cur.GetNextPrev(0, order);
            var before = cur.Position;
            var checkLinks = _snapshot.HasUnprotectedLinks;
            var counter = 0ul;

            while (!next.IsEmpty)
            {
                // The consumer can change a document between two rows: the limit grows with the new pages, and the
                // scan can pass the old nodes of a document that it returns later and then its new nodes.
                ENSURE(counter++ < 2 * this.MaxTraversalItemsCount, "Detected loop in FindAll({0})", index.Name);

                cur = this.GetLinkedNode(next);

                if (checkLinks) EnsureLinkedBack(cur, before, order);
                before = cur.Position;

                // stop if node is head/tail
                if (cur.Key.IsMinValue || cur.Key.IsMaxValue)
                {
                    EnsureEnd(index, cur, order);
                    yield break;
                }

                if (match != null && !match(cur.Key))
                {
                    next = cur.GetNextPrev(0, order);
                    this.Safepoint();
                    continue;
                }

                // Callers may safepoint before resuming this iterator, so never
                // read the yielded page-backed node after the suspension point.
                next = this.GetFollowing(cur, order);
                yield return cur;
            }

            // A complete list stops at the head/tail node above
            ENSURE(false, "index '{0}' ends before its last node", index.Name);
        }

        /// <summary>
        /// Find first node that index match with value .
        /// If index are unique, return unique value - if index are not unique, return first found (can start, middle or end)
        /// If not found but sibling = true and key are not found, returns next value index node (if order = Asc) or prev node (if order = Desc)
        /// </summary>
        public IndexNode Find(CollectionIndex index, BsonValue value, bool sibling, int order, bool skipEqual = false)
        {
            var leftNode = this.GetEdgeCursor(index, order);
            var counter = 0ul;
            var maxItemsCount = (ulong)_maxItemsCount + _snapshot.AdditionalTraversalItemsCount;

            for (int level = MAX_LEVEL_LENGTH - 1; level >= 0; level--)
            {
                var right = leftNode.ReadLink(level, order);

                while (right.IsEmpty == false)
                {
                    ENSURE(counter++ < maxItemsCount, "Detected loop in Find({0}, {1})", index.Name, value);

                    var rightNode = this.GetLinkedCursor(right);

                    var diff = rightNode.CompareKey(value, _collation);

                    if (diff == order && (level > 0 || !sibling)) break; // go down one level

                    if (diff == order && level == 0 && sibling)
                    {
                        // is head/tail?
                        var node = new IndexNode(rightNode);

                        return (node.Key.IsMinValue || node.Key.IsMaxValue) ? null : node;
                    }

                    // Exclusive seeks traverse equal keys at every skip-list level.
                    if (diff == 0 && !skipEqual)
                    {
                        return new IndexNode(rightNode);
                    }

                    leftNode = rightNode;
                    right = rightNode.ReadLink(level, order);
                }
            }

            return null;
        }
    }
}
