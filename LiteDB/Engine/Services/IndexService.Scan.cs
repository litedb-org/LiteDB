using System;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class IndexService
    {
        /// <summary>
        /// Set for a scan of a write snapshot over an index that can hold several nodes of one document. The consumer
        /// may delete or re-key the returned document before the scan continues, which removes all its nodes here.
        /// </summary>
        internal bool StepOverDocument { get; set; }

        /// <summary>
        /// Address where a scan continues after it returned this node. Must be read before the node is returned: with
        /// <see cref="StepOverDocument"/> it never belongs to the returned document, so changing that document keeps it valid.
        /// Empty when the next key is past the end of the scan: IN seeks every value, so looking further is quadratic.
        /// </summary>
        internal PageAddress GetFollowing(IndexNode node, int order, Func<BsonValue, bool> isPastEnd = null)
        {
            var next = node.GetNextPrev(0, order);

            if (!this.StepOverDocument) return next;

            var counter = 0ul;

            while (!next.IsEmpty)
            {
                ENSURE(counter++ < this.MaxTraversalItemsCount, "Detected loop in GetFollowing({0})", node.Position);

                var other = this.GetNode(next);

                if (isPastEnd != null && isPastEnd(other.Key)) return PageAddress.Empty;

                // head/tail have no document
                if (other.DataBlock != node.DataBlock) break;

                next = other.GetNextPrev(0, order);
            }

            return next;
        }
    }
}
