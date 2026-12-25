using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        private IEnumerable<BsonDocument> SysIndexes()
        {
            // get any transaction from current thread ID
            var transaction = _monitor.GetThreadTransaction();

            foreach (var collection in _header.GetCollections())
            {
                var snapshot = transaction.CreateSnapshot(LockMode.Read, collection.Key, false);

                // dropped by another connection since the list was read
                if (snapshot.CollectionPage == null) continue;

                foreach(var index in snapshot.CollectionPage.GetCollectionIndexes())
                {
                    yield return new BsonDocument
                    {
                        ["collection"] = collection.Key,
                        ["name"] = index.Name,
                        ["expression"] = index.Expression,
                        ["unique"] = index.Unique,
                        ["indexType"] = (int)index.IndexType,
                        ["vectorRepairDeferred"] = index.VectorRepairDeferred,
                        // Not persisted: vectors that committed deletes left hidden since this engine opened.
                        ["vectorRelinkFailures"] = _header.VectorRelinkFailures.Get(collection.Key, index.Name),
                    };
                }
            }
        }
    }
}