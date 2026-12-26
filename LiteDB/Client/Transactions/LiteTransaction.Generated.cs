using System;
using LiteDB.Engine;

namespace LiteDB
{
    internal sealed partial class LiteTransaction : ILiteGeneratedCollectionProvider
    {
        public ILiteCollection<T> GetGeneratedCollection<T>(string name, BsonAutoId autoId = BsonAutoId.ObjectId)
        {
            Utils.Reachability.Sometimes("api:ILiteGeneratedCollectionProvider.GetGeneratedCollection");
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentNullException(nameof(name));

            // A missing or unusable map is refused at admission, so it leaves the transaction usable.
            GeneratedLiteCollection<T> collection = null;
            return Run(
                () => (ILiteCollection<T>)new TransactionCollection<T>(this, collection),
                () => collection = GeneratedLiteCollection<T>.Create(name, autoId, _client));
        }

        /// <summary>A generated collection passes the fields that it can read without a document.</summary>
        internal IBsonDataReader Query(string collection, Query query, MappedFields fields = null) => Dispatch((owner: this, collection, query, fields), static state =>
        {
            var (owner, collection, query, fields) = state;
            if ((collection.StartsWith("$") && collection != "$indexes" && collection != "$cols") ||
                query.Into?.StartsWith("$") == true)
                throw new TransactionCapabilityException("External/system collection I/O is not supported inside transaction handles.");
            owner._calls.BeforeQuery(query);
            return (IBsonDataReader)owner._readers.Add(new TransactionReader(owner, owner._transaction.Engine.Query(collection, query, fields)));
        });
    }
}
