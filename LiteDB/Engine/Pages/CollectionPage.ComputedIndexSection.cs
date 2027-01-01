namespace LiteDB.Engine
{
    internal partial class CollectionPage
    {
        internal void RefuseOutdatedUniqueComputedIndex(string indexName, string collectionName, bool computedKeysCurrent)
        {
            if (computedKeysCurrent) return;

            var index = this.GetCollectionIndex(indexName);
            if (index == null || index.IndexType != 0 || !index.Unique || IndexExpressionIdentity.IsMemberPath(index.BsonExpr)) return;

            throw LiteException.InvalidVectorMetadata(
                $"Unique computed index '{indexName}' in collection '{collectionName}' has outdated keys " +
                "until computed indexes are rebuilt. Drop the index or resolve the documents that block the rebuild " +
                "before inserting or updating rows.");
        }
    }
}