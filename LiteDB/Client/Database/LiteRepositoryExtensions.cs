using System;

namespace LiteDB
{
    /// <summary>Operations every <see cref="ILiteRepository"/> gets without having to implement them.</summary>
    public static class LiteRepositoryExtensions
    {
        /// <summary>Find an entity by id, or return the default value if it is missing.</summary>
        public static T SingleOrDefaultById<T>(this ILiteRepository repository, BsonValue id, string collectionName = null)
        {
            Utils.Reachability.Sometimes("api:LiteRepositoryExtensions.SingleOrDefaultById");
            if (repository == null) throw new ArgumentNullException(nameof(repository));
            return repository.Query<T>(collectionName).SingleOrDefaultById(id);
        }
    }
}
