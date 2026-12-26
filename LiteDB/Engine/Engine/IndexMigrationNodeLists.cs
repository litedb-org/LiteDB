using System.Linq;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        /// <summary>
        /// The releases 5.0.6 to 5.0.11 could cut the list of index nodes of a document with a multikey index short. Its
        /// other nodes stay in their indexes, where every scan finds them, but no update or delete does. A damaged link has
        /// the same effect. A second index in the slot of the primary key cannot be told from it in the lists, see
        /// <see cref="CollectionPage.GetFreeSlot"/>. All secondary keys come from the documents, so the migration writes them again.
        /// </summary>
        private bool HasIncompleteNodeLists(Snapshot snapshot, IndexService indexer, IndexMigrationCapacity capacity, long indexNodes, long listedNodes)
        {
            var isShared = snapshot.CollectionPage.GetIndexesInPrimarySlot().Length > 0;

            if (indexNodes == listedNodes && !isShared) return false;

            if (indexNodes < listedNodes)
            {
                ENSURE(false, "the indexes of collection '{0}' have {1} nodes, but its documents list {2}", snapshot.CollectionName, indexNodes, listedNodes);
            }

            if (!isShared) Reachability.Sometimes("maintenance:incomplete-node-lists");

            // The other indexes are always built again, and count already
            foreach (var index in snapshot.CollectionPage.GetCollectionIndexes().Where(IsReusedSecondaryIndex))
            {
                var bytes = this.GetMigrationKeys(snapshot, indexer, index)
                    .Sum(x => (long)IndexNode.GetNodeLength(MAX_LEVEL_LENGTH, x.Key, out _) + BasePage.SLOT_SIZE);

                capacity.AddOrdinaryIndex(bytes, 0);
            }

            return true;
        }

        private void RebuildNodeLists(Snapshot snapshot, IndexService indexer)
        {
            var indexes = snapshot.CollectionPage.GetCollectionIndexes().Where(x => x.IndexType == 0 && x.Name != "_id").ToArray();

            snapshot.RetainEmptyIndexPages = true;

            // Reach the nodes through their indexes, which are complete
            foreach (var index in indexes) indexer.Clear(index);

            var hasSharedSlot = snapshot.CollectionPage.GetIndexesInPrimarySlot().Length > 0;

            foreach (var index in snapshot.CollectionPage.GetIndexesInPrimarySlot())
            {
                indexer.ChangeSlot(index, snapshot.CollectionPage.GetFreeSlot());
            }

            if (hasSharedSlot) snapshot.SortFreeIndexPages();

            foreach (var primary in indexer.FindAll(snapshot.CollectionPage.PK, LiteDB.Query.Ascending))
            {
                if (!primary.NextNode.IsEmpty) primary.SetNextNode(PageAddress.Empty);
                snapshot.Safepoint();
            }

            foreach (var index in indexes.Where(IsReusedSecondaryIndex)) this.RebuildOrdinaryIndex(snapshot, indexer, index);

            snapshot.RetainEmptyIndexPages = false;

            // Building an ordinary index again releases the pages it left empty. No vector index uses the ones in its list.
            if (!hasSharedSlot) return;
            foreach (var vector in snapshot.CollectionPage.GetVectorIndexes().ToArray()) snapshot.ReleaseEmptyIndexPages(vector.Index);
        }

        private static bool IsReusedSecondaryIndex(CollectionIndex index) =>
            index.IndexType == 0 && index.Name != "_id" && IndexExpressionIdentity.IsMemberPath(index.BsonExpr);
    }
}
