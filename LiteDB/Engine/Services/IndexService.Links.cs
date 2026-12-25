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

        /// <summary>Get the index that owns this node.</summary>
        internal static CollectionIndex GetOwner(CollectionIndex[] slots, IndexNode node)
        {
            var index = node.Slot < slots.Length ? slots[node.Slot] : null;

            if (index == null) ENSURE(false, "index node {0} belongs to slot {1}, which has no index", node.Position, node.Slot);

            return index;
        }
    }
}
