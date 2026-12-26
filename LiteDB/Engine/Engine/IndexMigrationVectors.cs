using static LiteDB.Constants;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        /// <summary>
        /// A vector index on an expression is always built again. One on a member is kept, unless its graph hides documents
        /// without a word: an empty root hides all of them, and two nodes for one document hide another.
        /// </summary>
        private bool HasToRebuildVectorIndex(Snapshot snapshot, IndexService indexer, CollectionIndex index, IndexMigrationCapacity capacity)
        {
            var metadata = snapshot.CollectionPage.GetVectorIndexMetadata(index.Name);
            ENSURE(metadata != null, "vector index '{0}' has no vector metadata", index.Name);

            var isKept = IndexExpressionIdentity.IsMemberPath(index.BsonExpr);
            var isEmpty = isKept && metadata.Root.IsEmpty;

            // A deferred repair has its own way to build the graph again
            if (isKept && index.VectorRepairDeferred) return false;
            if (isKept && !isEmpty && !this.HasRepeatedDocument(snapshot, metadata)) return false;

            var data = new DataService(snapshot, _disk.MAX_ITEMS_COUNT);
            var documents = 0L;
            var hasVector = false;

            foreach (var node in indexer.FindAll(snapshot.CollectionPage.PK, LiteDB.Query.Ascending))
            {
                var dataBlock = node.DataBlock;
                using (var reader = data.OpenReader(dataBlock))
                {
                    var document = reader.ReadDocument().GetValue();
                    var value = this.EvaluateStored(index, dataBlock, () => index.BsonExpr.ExecuteScalar(document, _header.Pragmas.Collation));
                    hasVector = hasVector || VectorIndexService.TryExtractVector(value, metadata.Dimensions, out _);
                }
                documents++;
                snapshot.Safepoint();
            }

            if (isEmpty && !hasVector) return false;

            capacity.AddVectorDocuments(documents, metadata.Dimensions);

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
    }
}
