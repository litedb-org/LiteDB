using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        private void ReorderMemberPathIndexes(Snapshot snapshot, IndexService indexer)
        {
            var sameLength = new List<KeyValuePair<PageAddress, BsonValue>>();
            var stale = this.FindStaleMemberPathDocuments(snapshot, indexer, null, sameLength, out _);
            this.RepairStaleMemberPathDocuments(snapshot, indexer, stale, sameLength);
            foreach (var index in snapshot.CollectionPage.GetCollectionIndexes())
            {
                if (index.IndexType == 0 && IndexExpressionIdentity.IsMemberPath(index.BsonExpr))
                    this.ReorderIndex(snapshot, indexer, index);
            }
        }

        /// <summary>
        /// Released engines kept a node when the old <c>==</c> found its key equal to the
        /// updated value, including the primary key of an updated document. That comparison
        /// rounded doubles to decimal and read a missing document field as null, so a
        /// document can hold 19.99m or {b:null} under a node keyed 19.99 or {a:null}. Old
        /// equality only relaxed numbers and the containers that hold them. EnsureIndex of
        /// the same engines generated date keys from local time, so a date of a repeated
        /// local hour can be stored under the key of another hour. Other key types always
        /// equal their documents and need no document read.
        /// </summary>
        private static bool MayHoldStaleKey(BsonValue key) => key.IsNumber || key.IsDateTime || key.IsDocument || key.IsArray;

        /// <summary>
        /// Primary-key positions of documents whose primary or member-path keys no longer
        /// equal their document under the current comparer. Migration reuses member-path
        /// nodes by their stored keys, so these must be regenerated from the document.
        /// If the right keys have the size of the stored ones, as with a wrong date,
        /// <paramref name="sameLength"/> gets the nodes and those keys instead: they are
        /// corrected in place and need no space.
        /// </summary>
        private List<PageAddress> FindStaleMemberPathDocuments(Snapshot snapshot, IndexService indexer, IndexMigrationCapacity capacity,
            List<KeyValuePair<PageAddress, BsonValue>> sameLength, out long listedNodes)
        {
            var collation = _header.Pragmas.Collation;
            var memberPaths = snapshot.CollectionPage.GetCollectionIndexes()
                .Where(x => x.IndexType == 0 && IndexExpressionIdentity.IsMemberPath(x.BsonExpr))
                .Except(snapshot.CollectionPage.GetIndexesInPrimarySlot()) // these are always built again
                .ToArray();
            var primarySlot = snapshot.CollectionPage.PK.Slot;
            var slots = new HashSet<byte>(memberPaths.Select(x => x.Slot));
            var owners = snapshot.CollectionPage.GetCollectionIndexesSlots();
            var data = new DataService(snapshot, _disk.MAX_ITEMS_COUNT);
            var stale = new List<PageAddress>();
            long repairBytes = 0;
            var listed = 0L;

            foreach (var primary in indexer.FindAll(snapshot.CollectionPage.PK, LiteDB.Query.Ascending))
            {
                // Read the nodes before any safepoint can release these nodes.
                var position = primary.Position;
                var dataBlock = primary.DataBlock;
                var stored = indexer.GetNodeList(position)
                    .Where(x =>
                    {
                        if (IndexService.GetOwner(owners, x).IndexType == 0) listed++;
                        return slots.Contains(x.Slot) && (x.Slot != primarySlot || x.Position == position);
                    })
                    .ToArray();
                if (stored.Any(x => MayHoldStaleKey(x.Key)))
                {
                    BsonDocument document;
                    using (var reader = data.OpenReader(dataBlock, utcDate: true))
                        document = reader.ReadDocument().GetValue();
                    var keys = memberPaths.Select(index => new KeyValuePair<CollectionIndex, BsonValue[]>(
                        index, index.BsonExpr.GetIndexKeys(document, collation).ToArray())).ToArray();
                    var changed = new List<KeyValuePair<PageAddress, BsonValue>>();
                    if (keys.All(x => TryMatchKeys(stored.Where(s => s.Slot == x.Key.Slot).ToArray(), x.Value, collation, changed)))
                    {
                        if (changed.Count > 0)
                        {
                            // Never write a key into a damaged node
                            foreach (var node in stored) node.EnsureLength();
                        }
                        sameLength?.AddRange(changed);
                    }
                    else
                    {
                        // The key can also differ because its node is damaged: never repair around links that are wrong
                        foreach (var node in indexer.GetNodeList(position)) node.EnsureLength();

                        foreach (var key in keys.SelectMany(x => x.Value))
                        {
                            if (!IndexNode.IsPossibleKey(key)) ENSURE(false, "document at {0} has {1} in an indexed field", dataBlock, key);

                            if (!IndexNode.IsValidKey(key))
                            {
                                Reachability.Sometimes("refusal:index-migration-invalid-key");
                                throw LiteException.InvalidIndexKey("Invalid key while migrating collection " + snapshot.CollectionName);
                            }
                            repairBytes += IndexNode.GetNodeLength(MAX_LEVEL_LENGTH, key, out _) + BasePage.SLOT_SIZE;
                        }
                        stale.Add(position);
                    }
                }
                snapshot.Safepoint();
            }
            listedNodes = listed;
            capacity?.AddOrdinaryIndex(repairBytes, 0);
            return stale;
        }

        /// <summary>
        /// Pairs the stored keys of one document in one index with the keys it should have. A key that can be
        /// overwritten is added to <paramref name="sameLength"/>. False: the nodes must be replaced.
        /// </summary>
        private static bool TryMatchKeys(IndexNode[] stored, BsonValue[] expected, Collation collation, List<KeyValuePair<PageAddress, BsonValue>> sameLength)
        {
            if (stored.Length != expected.Length) return false;
            var left = stored.OrderBy(x => x.Key, collation).ToArray();
            var right = expected.OrderBy(x => x, collation).ToArray();
            for (var i = 0; i < left.Length; i++)
            {
                var key = left[i].Key;
                if (key.IsDateTime && right[i].IsDateTime && IsSameMillisecond(key.AsDateTime, right[i].AsDateTime)) continue;
                if (key.CompareTo(right[i], collation) == 0) continue;
                // not valid as keys: the caller refuses them
                if (right[i].IsMinValue || right[i].IsMaxValue) return false;
                if (IndexNode.GetKeyLength(key, true) != IndexNode.GetKeyLength(right[i], true)) return false;
                sameLength.Add(new KeyValuePair<PageAddress, BsonValue>(left[i].Position, right[i]));
            }
            return true;
        }

        /// <summary>
        /// DateTime.MaxValue has ticks below a millisecond, which a key loses when it is read in a zone east of UTC.
        /// Collecting all those keys would only cost memory and write the same bytes again.
        /// </summary>
        private static bool IsSameMillisecond(DateTime left, DateTime right) =>
            left.ToUniversalTime().Ticks / TimeSpan.TicksPerMillisecond == right.ToUniversalTime().Ticks / TimeSpan.TicksPerMillisecond;

        /// <summary>
        /// Overwrites the keys whose size stays the same, then replaces every primary and member-path node of the stale documents with keys
        /// generated from the document. Other indexes are regenerated later. Nodes are
        /// linked into the still-unordered lists here; <see cref="ReorderIndex"/> orders them.
        /// </summary>
        private void RepairStaleMemberPathDocuments(Snapshot snapshot, IndexService indexer, List<PageAddress> stale,
            List<KeyValuePair<PageAddress, BsonValue>> sameLength)
        {
            foreach (var item in sameLength)
            {
                indexer.GetNode(item.Key).SetKeyOfSameLength(item.Value);
                snapshot.Safepoint();
            }
            if (stale.Count == 0) return;
            var collation = _header.Pragmas.Collation;
            var col = snapshot.CollectionPage;
            var memberPaths = col.GetCollectionIndexes()
                .Where(x => x.IndexType == 0 && x.Name != "_id" && IndexExpressionIdentity.IsMemberPath(x.BsonExpr))
                .Select(x => x.Name).ToArray();
            var blocks = new List<PageAddress>(stale.Count);

            // Remove every stale node first: a stored key may equal another document's
            // corrected key, and unique inserts must only see validated document keys.
            foreach (var position in stale)
            {
                blocks.Add(indexer.GetNode(position).DataBlock);
                indexer.DeleteAll(position);
                snapshot.Safepoint();
            }

            var data = new DataService(snapshot, _disk.MAX_ITEMS_COUNT);
            foreach (var dataBlock in blocks)
            {
                BsonDocument document;
                using (var reader = data.OpenReader(dataBlock, utcDate: true))
                    document = reader.ReadDocument().GetValue();
                var last = indexer.AddNode(col.PK, document["_id"], dataBlock, null);
                foreach (var name in memberPaths)
                {
                    var index = col.GetCollectionIndex(name);
                    foreach (var key in index.BsonExpr.GetIndexKeys(document, collation))
                        last = indexer.AddNode(index, key, dataBlock, last);
                }
                snapshot.Safepoint();
            }
        }
    }
}
