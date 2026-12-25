using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class IndexService
    {
        /// <summary>Get the node behind a link that a healthy index never leaves empty.</summary>
        private IndexNode GetLinkedNode(PageAddress address)
        {
            var node = this.GetNode(address);

            ENSURE(node != null, "index link must point to a node, but it is empty");

            return node;
        }

        /// <summary>
        /// Get the node before the first key in this order. A damaged address can lead to another node of the index, and
        /// a scan from there silently leaves out all keys before it.
        /// </summary>
        internal IndexNode GetEdge(CollectionIndex index, int order)
        {
            var ascending = order == Query.Ascending;
            var node = this.GetLinkedNode(ascending ? index.Head : index.Tail);

            if (node.Slot != index.Slot || !(ascending ? node.Key.IsMinValue : node.Key.IsMaxValue))
            {
                ENSURE(false, "index '{0}' starts at node {1}, which is not one of its ends", index.Name, node.Position);
            }

            return node;
        }

        /// <summary>Get the index that owns this node.</summary>
        internal static CollectionIndex GetOwner(CollectionIndex[] slots, IndexNode node)
        {
            var index = node.Slot < slots.Length ? slots[node.Slot] : null;

            if (index == null) ENSURE(false, "index node {0} belongs to slot {1}, which has no index", node.Position, node.Slot);

            return index;
        }
    }
}
