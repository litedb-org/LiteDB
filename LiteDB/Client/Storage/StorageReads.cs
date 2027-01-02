namespace LiteDB
{
    /// <summary>
    /// Reads of the file storage. A storage call can run inside a write operation of its thread, such as in a document
    /// source. Its reads must then show what that operation has stored, in every connection mode.
    /// </summary>
    internal static class StorageReads
    {
        internal static T FindCurrent<T>(this ILiteCollection<T> collection, BsonValue id) =>
            collection.QueryCurrent().Where(BsonExpression.Create("_id = @0", id)).FirstOrDefault();

        /// <summary>
        /// A document that belongs to one of another collection, such as a chunk of a file. In a transaction of the caller
        /// both come from the same commits, also when they were replaced between the first reads of the two collections.
        /// </summary>
        internal static T FindCurrent<T>(this ILiteCollection<T> collection, BsonValue id, string inStateOf)
        {
            var query = collection.QueryCurrent().Where(BsonExpression.Create("_id = @0", id));
            (query as LiteQueryable<T>)?.InStateOf(inStateOf);
            return query.FirstOrDefault();
        }

        /// <summary>
        /// Without the ReadTransform: the result is no document of the collection.
        /// </summary>
        internal static bool ExistsCurrent<T>(this ILiteCollection<T> collection, string predicate, params BsonValue[] args)
        {
            var query = collection.QueryCurrent().Where(BsonExpression.Create(predicate, args));
            (query as LiteQueryable<T>)?.SkipReadTransform();
            return query.Exists();
        }

        /// <summary>
        /// A document as it is stored, without a lock and without code of the caller.
        /// </summary>
        internal static BsonDocument PeekStored(this ILiteCollection<BsonDocument> collection, BsonValue id)
        {
            var query = collection.QueryCurrent().Where("_id = @0", id);
            (query as LiteQueryable<BsonDocument>)?.SkipReadTransform();
            return query.FirstOrDefault();
        }

        internal static ILiteQueryable<T> QueryCurrent<T>(this ILiteCollection<T> collection)
        {
            var query = collection.Query();
            (query as LiteQueryable<T>)?.ReadOwnWrites();
            return query;
        }
    }
}
