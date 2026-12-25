namespace LiteDB
{
    /// <summary>
    /// Reads of the file storage. A storage call can run inside a write operation of its thread, such as in a document
    /// source. Its reads must then show what that operation has stored, in every connection mode.
    /// </summary>
    internal static class StorageReads
    {
        internal static T FindCurrent<T>(this ILiteCollection<T> collection, BsonValue id) =>
            Current(collection, BsonExpression.Create("_id = @0", id)).FirstOrDefault();

        internal static bool ExistsCurrent<T>(this ILiteCollection<T> collection, string predicate, params BsonValue[] args) =>
            Current(collection, BsonExpression.Create(predicate, args)).Exists();

        private static ILiteQueryable<T> Current<T>(ILiteCollection<T> collection, BsonExpression predicate)
        {
            var query = collection.Query();
            (query as LiteQueryable<T>)?.ReadOwnWrites();
            return query.Where(predicate);
        }
    }
}
