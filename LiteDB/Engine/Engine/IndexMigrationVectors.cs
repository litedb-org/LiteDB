using System.Linq;
using LiteDB.Vector;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        /// <summary>
        /// A vector index on an expression is always built again. One on a member is kept, unless its graph hides documents
        /// without a word: an empty root hides all of them, and two nodes for one document hide another. The pages of a
        /// collection do not tell which index owns them, so its vector indexes are built again together.
        /// </summary>
        private bool HasToRebuildVectorIndexes(Snapshot snapshot, IndexService indexer, IndexMigrationCapacity capacity)
        {
            var indexes = snapshot.CollectionPage.GetCollectionIndexes().Where(x => x.IndexType != 0)
                .Select(x => (Index: x, Metadata: snapshot.CollectionPage.GetVectorIndexMetadata(x.Name))).ToArray();

            foreach (var item in indexes) ENSURE(item.Metadata != null, "vector index '{0}' has no vector metadata", item.Index.Name);

            // A deferred repair has its own way to build the graph again
            var kept = indexes.Where(x => IndexExpressionIdentity.IsMemberPath(x.Index.BsonExpr) && !x.Index.VectorRepairDeferred).ToArray();
            var empty = kept.Where(x => x.Metadata.Root.IsEmpty).ToArray();
            var isRequired = indexes.Any(x => !IndexExpressionIdentity.IsMemberPath(x.Index.BsonExpr)) ||
                kept.Any(x => !x.Metadata.Root.IsEmpty && this.HasRepeatedDocument(snapshot, x.Metadata));

            if (!isRequired && empty.Length == 0) return false;

            var data = new DataService(snapshot, _disk.MAX_ITEMS_COUNT);
            var vectors = new long[indexes.Length];

            foreach (var node in indexer.FindAll(snapshot.CollectionPage.PK, LiteDB.Query.Ascending))
            {
                var dataBlock = node.DataBlock;
                using (var reader = data.OpenReader(dataBlock))
                {
                    var document = reader.ReadDocument().GetValue();
                    for (var i = 0; i < indexes.Length; i++)
                    {
                        var index = indexes[i].Index;
                        var value = this.EvaluateStored(index, dataBlock, () => index.BsonExpr.ExecuteScalar(document, _header.Pragmas.Collation));
                        if (!VectorIndexService.TryExtractVector(value, indexes[i].Metadata.Dimensions, out _)) continue;
                        vectors[i]++;
                        isRequired = isRequired || empty.Contains(indexes[i]);
                    }
                }
                snapshot.Safepoint();
            }

            if (!isRequired) return false;

            for (var i = 0; i < indexes.Length; i++) capacity.AddVectorDocuments(vectors[i], indexes[i].Metadata.Dimensions);

            return true;
        }

        private bool HasRepeatedDocument(Snapshot snapshot, VectorIndexMetadata metadata)
        {
            try
            {
                return new VectorIndexService(snapshot, _header.Pragmas.Collation).HasRepeatedDocument(metadata);
            }
            catch (LiteException ex) when (ex.ErrorCode == LiteException.INVALID_DATAFILE_STATE)
            {
                // The first search or write that meets the damage reports it. Everything else in the file can be used until then.
                return false;
            }
        }

        private void RebuildVectorIndexes(string collection, Snapshot snapshot)
        {
            var indexes = snapshot.CollectionPage.GetVectorIndexes().ToArray();

            new VectorIndexService(snapshot, _header.Pragmas.Collation).DropAll();

            foreach (var item in indexes) snapshot.CollectionPage.DeleteCollectionIndex(item.Index.Name);

            foreach (var item in indexes)
            {
                this.EnsureVectorIndex(collection, item.Index.Name, item.Index.Expression,
                    new VectorIndexOptions(item.Metadata.Dimensions, item.Metadata.Metric));
            }
        }
    }
}
