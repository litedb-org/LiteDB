using System;

namespace LiteDB.Engine
{
    internal sealed partial class VectorIndexService
    {
        public void Upsert(CollectionIndex index, VectorIndexMetadata metadata, BsonDocument document, PageAddress dataBlock)
        {
            _snapshot.RequireVectorVersion();
            if (this.IsRepairDeferred(metadata))
            {
                this.RetryDeferredRepair(metadata, PageAddress.Empty);
                return;
            }
            var value = index.BsonExpr.ExecuteScalar(index.AsStored(document), _collation);

            if (!TryExtractVector(value, metadata.Dimensions, out var vector))
            {
                this.Delete(metadata, dataBlock);
                return;
            }

            var witnesses = this.RemoveExisting(metadata, dataBlock);
            if (this.IsRepairDeferred(metadata)) return;
            this.Insert(metadata, dataBlock, vector);
            // The insert can drop links too: judge the old vector's neighbours after both halves.
            this.SettleWitnesses(metadata, witnesses);
        }

        public void Delete(VectorIndexMetadata metadata, PageAddress dataBlock)
        {
            _snapshot.RequireVectorVersion();
            if (this.IsRepairDeferred(metadata))
            {
                this.RetryDeferredRepair(metadata, dataBlock);
                return;
            }
            this.SettleWitnesses(metadata, this.RemoveExisting(metadata, dataBlock));
        }

        private PageAddress[] RemoveExisting(VectorIndexMetadata metadata, PageAddress dataBlock)
        {
            return this.TryFindNode(metadata, dataBlock, out var address, out var node)
                ? this.RemoveNode(metadata, address, node)
                : Array.Empty<PageAddress>();
        }

    }
}
