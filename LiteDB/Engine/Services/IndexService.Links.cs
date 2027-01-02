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

        /// <summary>The same without decoding its key, which the caller compares or checks.</summary>
        private IndexNodeCursor GetLinkedCursor(PageAddress address)
        {
            var cursor = this.GetCursor(address);

            ENSURE(!cursor.IsEmpty, "index link must point to a node, but it is empty");

            return cursor;
        }

        /// <summary>
        /// Get the node before the first key in this order. A damaged address can lead to another node of the index, and
        /// a scan from there silently leaves out all keys before it.
        /// </summary>
        internal IndexNode GetEdge(CollectionIndex index, int order) => new IndexNode(this.GetEdgeCursor(index, order));

        private IndexNodeCursor GetEdgeCursor(CollectionIndex index, int order)
        {
            var ascending = order == Query.Ascending;
            var node = this.GetLinkedCursor(ascending ? index.Head : index.Tail);

            if (node.ReadSlot() != index.Slot || node.ReadKeyType() != (ascending ? BsonType.MinValue : BsonType.MaxValue))
            {
                ENSURE(false, "index '{0}' starts at node {1}, which is not one of its ends", index.Name, node.Position);
            }

            EnsureNothingBehind(index, node, -order);

            return node;
        }

        /// <summary>A link that skips nodes leads to a node that another one points back to.</summary>
        private static void EnsureLinkedBack(IndexNode node, PageAddress before, int order)
        {
            if (node.GetNextPrev(0, -order) != before) ENSURE(false, "index node {0} follows {1}, but links back to {2}", node.Position, before, node.GetNextPrev(0, -order));
        }

        /// <summary>All nodes in the list of one document lead to its data. A damaged link continues in the list of another one.</summary>
        private static void EnsureSameDocument(IndexNode node, PageAddress dataBlock)
        {
            if (node.DataBlock != dataBlock) ENSURE(false, "index node {0} leads to {1}, but is in the list of document {2}", node.Position, node.DataBlock, dataBlock);
        }

        private static void EnsureEnd(CollectionIndex index, IndexNode node, int order)
        {
            if (node.Slot != index.Slot || node.Position != (order == Query.Ascending ? index.Tail : index.Head))
            {
                ENSURE(false, "index node {0} is not the end of index '{1}', but has its key", node.Position, index.Name);
            }

            EnsureNothingBehind(index, node.Cursor, order);
        }

        /// <summary>
        /// The first releases of 5.0 put the keys behind the end when they run on a newer .NET version. No scan finds
        /// these documents, but a rebuild does.
        /// </summary>
        private static void EnsureNothingBehind(CollectionIndex index, IndexNodeCursor end, int order)
        {
            var behind = end.ReadLink(0, order);

            if (!behind.IsEmpty) ENSURE(false, "index '{0}' has node {1} behind its end {2}", index.Name, behind, end.Position);
        }

        /// <summary>
        /// Releases 5.0.0 to 5.0.3 running on a newer .NET linked nodes behind the tail. Only a seek reaches those, so a
        /// scan, and a migration that scans, would silently miss their documents. A rebuild reads the data pages instead.
        /// Scans check their ends too, but this one refuses before the first row and leaves other collections readable.
        /// </summary>
        internal void EnsureEndsAtTail(CollectionIndex index)
        {
            if (this.GetLinkedNode(index.Tail).Next[0].IsEmpty) return;

            // This marks the file for AutoRebuild if it ends an open
            throw new LiteException(LiteException.INVALID_DATAFILE_STATE,
                $"Index '{index.Name}' of collection '{_snapshot.CollectionName}' has entries behind its end, so reading it would miss documents. " +
                "Open the database writable with `auto-rebuild=true`, twice if the first open fails, to rebuild it from its documents.")
            { PreserveStorageOnRefusal = true };
        }

        /// <summary>
        /// Delete all keys of this index, but not its ends. Only the lowest level was checked, so do not follow the others.
        /// </summary>
        internal void Clear(CollectionIndex index)
        {
            var counter = 0ul;
            var next = this.GetEdge(index, Query.Ascending).Next[0];

            while (true)
            {
                var node = this.GetLinkedNode(next);

                if (node.Key.IsMaxValue) break;

                this.CountStep(ref counter, index.Name);
                next = node.Next[0];
                node.Page.DeleteIndexNode(node.Position.Index);
                _snapshot.AddOrRemoveFreeIndexList(node.Page, ref index.FreeIndexPageList);
                _snapshot.Safepoint();
            }

            for (byte level = 0; level < MAX_LEVEL_LENGTH; level++)
            {
                this.GetNode(index.Head).SetNext(level, level == 0 ? index.Tail : PageAddress.Empty);
                this.GetNode(index.Tail).SetPrev(level, level == 0 ? index.Head : PageAddress.Empty);
            }
        }

        /// <summary>Give an index without keys another slot.</summary>
        internal void ChangeSlot(CollectionIndex index, byte slot)
        {
            index.Slot = slot;

            if (index.IndexType == 0)
            {
                this.GetNode(index.Head).SetSlot(slot);
                this.GetNode(index.Tail).SetSlot(slot);
            }
            else _snapshot.CollectionPage.GetVectorIndexMetadata(index.Name).Slot = slot;

            _snapshot.CollectionPage.IsDirty = true;
        }

        /// <summary>Count one step of a scan. A circular list would never end.</summary>
        internal void CountStep(ref ulong counter, string name)
        {
            // The consumer can add nodes while it scans, see FindAll
            if (counter++ >= 2 * this.MaxTraversalItemsCount) ENSURE(false, "Detected loop in index '{0}'", name);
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
