using System;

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
    }
}
