namespace LiteDB
{
    public sealed partial class BsonExpression
    {
        /// <summary>
        /// Get the index key of a document when this expression can only produce one, without the iterator
        /// and the duplicate check of <see cref="GetIndexKeys"/>. Returns false, evaluating nothing, for an
        /// expression that can return any other number of keys: the caller must then use GetIndexKeys.
        /// </summary>
        /// <remarks>
        /// IsScalar is not a guess about the result. It selects which delegate the expression was compiled
        /// to, and the scalar delegate returns exactly one value (possibly null or an array, which is still
        /// one key). Execute tests the same flag.
        /// </remarks>
        internal bool TryGetSingleIndexKey(BsonDocument doc, Collation collation, out BsonValue key)
        {
            if (this.IsScalar)
            {
                key = this.ExecuteScalar(doc, collation);
                return true;
            }

            key = null;
            return false;
        }
    }
}
