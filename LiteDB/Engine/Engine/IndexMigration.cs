using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB.Vector;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        private void MigrateIndexOrdering()
        {
            if (_header.Pragmas.IndexOrderVersion == EnginePragmas.INDEX_ORDER_VERSION)
            {
                this.ValidateLegacyCollation();
                return;
            }

            if (_settings.ReadOnlyStorage && !_settings.ReadOnly) throw new ReadOnlyOpenRequiredException();
            if (_settings.ReadOnly)
            {
                // The stale ordering stays visible through EnginePragmas.IndexesOrdered;
                // queries then use full scans instead of seeking these indexes.
                if (_settings.LegacyIndexScan) return;
                Reachability.Sometimes("refusal:readonly-open-needs-index-migration");
                throw new LiteException(0, "Database index ordering/collation requires migration. " +
                    "Open the database writable once to automatically rebuild its indexes, or add " +
                    "`legacy index scan=true` (LegacyIndexScan) to this read-only connection to query " +
                    "it with full scans instead of its indexes.");
            }

            // A drain that cannot run refuses the conversion below, after every document and unique
            // key was validated; in shared mode each operation retries while a lease lasts. Refuse
            // before validating when it is already known that the drain cannot run.
            if (!_disk.ChecksumsEnabled && _walIndex.DrainBlocked()) throw ConversionBlocked();

            // Traverse links, never seek using the new comparer in an old skip list.
            // Inspect all structures and unique keys before any persistent mutation.
            this.ValidateLegacyCollation(migrating: true);
            var capacity = new IndexMigrationCapacity(_header, _settings.IndexMigrationLimitSize);
            var incomplete = new HashSet<string>();
            var validation = _monitor.GetTransaction(true, true, out _);
            try
            {
                foreach (var collection in _header.GetCollections())
                {
                    var snapshot = validation.CreateSnapshot(LockMode.Read, collection.Key, false);
                    var indexer = new IndexService(snapshot, _header.Pragmas.Collation, _disk.MAX_ITEMS_COUNT);
                    var indexNodes = 0L;
                    foreach (var index in snapshot.CollectionPage.GetCollectionIndexes())
                    {
                        ENSURE(index.HasValidUnique, "index '{0}' has an invalid unique flag", index.Name);

                        if (index.IndexType != 0)
                        {
                            this.ValidateVectorMigration(snapshot, indexer, index, capacity);
                            continue;
                        }
                        var memberPath = IndexExpressionIdentity.IsMemberPath(index.BsonExpr);
                        if (memberPath)
                        {
                            // Its nodes are reused: reach each one now, not after the file was converted
                            foreach (var _ in indexer.FindAll(index, LiteDB.Query.Ascending))
                            {
                                indexNodes++;
                                snapshot.Safepoint();
                            }
                            if (!index.Unique) continue;
                        }
                        using (var sort = index.Unique ? new SortService(_sortDisk,
                            new[] { LiteDB.Query.Ascending }, _header.Pragmas) : null)
                        {
                            var keys = this.GetMigrationKeys(snapshot, indexer, index);
                            if (sort != null)
                            {
                                sort.Insert(keys);
                                keys = sort.Sort();
                            }
                            BsonValue previous = null;
                            var previousNode = PageAddress.Empty;
                            long maximumNodeBytes = 0;
                            foreach (var item in keys)
                            {
                                if (index.Unique && previous != null &&
                                    previous.CompareTo(item.Key, _header.Pragmas.Collation) == 0)
                                {
                                    // Two primary keys never share a document: one of them has a damaged address
                                    if (indexer.GetNode(previousNode).DataBlock == indexer.GetNode(item.Value).DataBlock)
                                    {
                                        ENSURE(false, "index nodes {0} and {1} lead to the same document", previousNode, item.Value);
                                    }

                                    Reachability.Sometimes("refusal:index-migration-duplicate-key");
                                    throw LiteException.IndexDuplicateKey(index.Name, item.Key);
                                }
                                maximumNodeBytes += IndexNode.GetNodeLength(MAX_LEVEL_LENGTH, item.Key, out _) + BasePage.SLOT_SIZE;
                                previous = item.Key;
                                previousNode = item.Value;
                            }
                            if (!memberPath)
                            {
                                var pages = new HashSet<uint> { index.Head.PageID, index.Tail.PageID };
                                foreach (var node in indexer.FindAll(index, LiteDB.Query.Ascending))
                                {
                                    indexNodes++;
                                    pages.Add(node.Position.PageID);
                                    snapshot.Safepoint();
                                }
                                capacity.AddOrdinaryIndex(maximumNodeBytes, pages.Count);
                            }
                        }
                    }
                    this.FindStaleMemberPathDocuments(snapshot, indexer, capacity, out var listedNodes);
                    if (this.HasIncompleteNodeLists(snapshot, indexer, capacity, indexNodes, listedNodes)) incomplete.Add(collection.Key);
                }
                capacity.Validate(validation.CreateSnapshot(LockMode.Read, "$migration_capacity", false), _header);
            }
            finally { _monitor.ReleaseTransaction(validation); }

            // Conversion replaces the legacy WAL, so it must be drained completely first.
            // A lease-aware checkpoint skips or limits its work while other connections may
            // read the WAL; discarding what it left would lose committed transactions. A
            // refused conversion changes neither file; a drain trims partial pages first.
            if (!_disk.ChecksumsEnabled && !_walIndex.TryDrain()) throw ConversionBlocked();
            _disk.TrimTrailingPages();
            if (!_disk.ChecksumsEnabled)
            {
                _walIndex.Clear();
                _disk.EnableChecksums(ref _header);
                _monitor.Dispose();
                _monitor = new TransactionMonitor(_header, _locker, _disk, _walIndex, _settings.TransactionPageLimit);
            }
            // Old binaries must reject even an unconfirmed migration WAL. The order
            // revision stays zero until the same transaction commits every index.
            _disk.PromoteFileFormat(HeaderPage.INDEX_FILE_VERSION);
            _header.EnsureVersion(HeaderPage.INDEX_FILE_VERSION);

            this.BeginTrans();
            try
            {
                var transaction = _monitor.GetTransaction(true, false, out _);
                transaction.Pages.IndexMigrationLimitSize = _settings.IndexMigrationLimitSize;
                foreach (var collection in _header.GetCollections())
                {
                    var snapshot = transaction.CreateSnapshot(LockMode.Write, collection.Key, false);
                    var indexer = new IndexService(snapshot, _header.Pragmas.Collation, _disk.MAX_ITEMS_COUNT);
                    if (incomplete.Contains(collection.Key)) this.RebuildNodeLists(snapshot, indexer);
                    this.RepairStaleMemberPathDocuments(snapshot, indexer,
                        this.FindStaleMemberPathDocuments(snapshot, indexer, null, out _));
                    foreach (var index in snapshot.CollectionPage.GetCollectionIndexes())
                    {
                        if (index.IndexType == 0 && IndexExpressionIdentity.IsMemberPath(index.BsonExpr))
                            this.ReorderIndex(snapshot, indexer, index);
                    }
                    var indexes = snapshot.CollectionPage.GetCollectionIndexes()
                        .Where(x => !IndexExpressionIdentity.IsMemberPath(x.BsonExpr))
                        .Select(x => new
                        {
                            x.Name, x.Expression, x.Unique,
                            Vector = snapshot.CollectionPage.GetVectorIndexMetadata(x.Name)
                        }).ToArray();

                    foreach (var index in indexes)
                    {
                        // Re-evaluate expressions and multikey distinctness from BSON,
                        // since the old comparison could have omitted keys entirely.
                        if (index.Vector == null)
                            this.RebuildOrdinaryIndex(snapshot, indexer,
                                snapshot.CollectionPage.GetCollectionIndex(index.Name));
                        else
                        {
                            this.DropIndex(collection.Key, index.Name);
                            this.EnsureVectorIndex(collection.Key, index.Name, index.Expression,
                                new VectorIndexOptions(index.Vector.Dimensions, index.Vector.Metric));
                        }
                    }
                }
                transaction.Pages.Commit += header =>
                {
                    if (_settings.IndexMigrationLimitSize.HasValue)
                        header.Pragmas.Set(Pragmas.LIMIT_SIZE, _settings.IndexMigrationLimitSize.Value, true);
                    header.Pragmas.CompleteIndexMigration();
                };
                this.Commit();
            }
            catch (Exception ex)
            {
                // Never append rollback pages after a failed/torn migration write.
                // Fatal I/O closes the engine; the next open restores committed WAL.
                if (_state.Handle(ex) && !_state.Disposed) this.Rollback();
                throw;
            }
        }

        private void RebuildOrdinaryIndex(Snapshot snapshot, IndexService indexer, CollectionIndex index)
        {
            snapshot.RetainEmptyIndexPages = true;
            // Keep the sentinels and metadata. Empty indexes need no replacement
            // pages, and node deletion returns unused pages to the database on commit.
            foreach (var primary in indexer.FindAll(snapshot.CollectionPage.PK, LiteDB.Query.Ascending))
            {
                var remove = new HashSet<PageAddress>(indexer.GetNodeList(primary.Position)
                    .Where(x => x.Slot == index.Slot).Select(x => x.Position));
                if (remove.Count != 0) indexer.DeleteList(primary.Position, remove);
                snapshot.Safepoint();
            }
            var data = new DataService(snapshot, _disk.MAX_ITEMS_COUNT);
            foreach (var primary in indexer.FindAll(snapshot.CollectionPage.PK, LiteDB.Query.Ascending))
            {
                var position = primary.Position;
                var dataBlock = primary.DataBlock;
                using (var reader = data.OpenReader(dataBlock))
                {
                    var document = reader.ReadDocument().GetValue();
                    var last = indexer.GetNodeList(position).Last();
                    foreach (var key in index.BsonExpr.GetIndexKeys(document, _header.Pragmas.Collation))
                        last = indexer.AddNode(index, key, dataBlock, last);
                }
                snapshot.Safepoint();
            }
            snapshot.ReleaseEmptyIndexPages(index);
            snapshot.CollectionPage.IsDirty = true;
        }

        private static LiteException ConversionBlocked() => new LiteException(LiteException.LOCK_TIMEOUT,
            "Cannot convert this legacy database while another connection may still read its log " +
            "file (a shared reader holds a snapshot, or the reader registry cannot be inspected). " +
            "Close the other connections, or make the registry readable, and open it again.");

        private void ValidateVectorMigration(Snapshot snapshot, IndexService indexer, CollectionIndex index, IndexMigrationCapacity capacity)
        {
            var metadata = snapshot.CollectionPage.GetVectorIndexMetadata(index.Name);
            ENSURE(metadata != null, "vector index '{0}' has no vector metadata", index.Name);
            if (IndexExpressionIdentity.IsMemberPath(index.BsonExpr)) return;
            var data = new DataService(snapshot, _disk.MAX_ITEMS_COUNT);
            foreach (var node in indexer.FindAll(snapshot.CollectionPage.PK, LiteDB.Query.Ascending))
            {
                var dataBlock = node.DataBlock;
                using (var reader = data.OpenReader(dataBlock))
                {
                    var document = reader.ReadDocument().GetValue();
                    this.EvaluateStored(index, dataBlock, () => index.BsonExpr.ExecuteScalar(document, _header.Pragmas.Collation));
                }
                capacity.AddVectorDocument(metadata.Dimensions);
                snapshot.Safepoint();
            }
        }

        private IEnumerable<KeyValuePair<BsonValue, PageAddress>> GetMigrationKeys(
            Snapshot snapshot, IndexService indexer, CollectionIndex index)
        {
            var data = new DataService(snapshot, _disk.MAX_ITEMS_COUNT);
            foreach (var node in indexer.FindAll(snapshot.CollectionPage.PK, LiteDB.Query.Ascending))
            {
                // Capture addresses before any safepoint can release this node.
                var position = node.Position;
                var dataBlock = node.DataBlock;
                using (var reader = data.OpenReader(dataBlock))
                {
                    var document = reader.ReadDocument().GetValue();
                    foreach (var key in this.EvaluateStored(index, dataBlock, () => index.BsonExpr.GetIndexKeys(document, _header.Pragmas.Collation).ToArray()))
                    {
                        if (!IndexNode.IsPossibleKey(key)) ENSURE(false, "document at {0} has {1} as key of index '{2}'", dataBlock, key, index.Name);

                        if (!IndexNode.IsValidKey(key))
                        {
                            Reachability.Sometimes("refusal:index-migration-invalid-key");
                            throw LiteException.InvalidIndexKey("Invalid key while migrating index " + index.Name);
                        }
                        yield return new KeyValuePair<BsonValue, PageAddress>(key, position);
                    }
                }
                snapshot.Safepoint();
            }
        }

        /// <summary>No document was stored that its index could not evaluate: a value of it is damaged.</summary>
        private T EvaluateStored<T>(CollectionIndex index, PageAddress dataBlock, Func<T> evaluate)
        {
            try
            {
                return evaluate();
            }
            catch (Exception ex) when (StorageDamage.IsEvaluationFailure(ex))
            {
                throw StorageDamage.Report(ex, $"document at {dataBlock}, which index '{index.Name}' cannot evaluate,");
            }
        }

        private void ReorderIndex(Snapshot snapshot, IndexService indexer, CollectionIndex index)
        {
            using (var sort = new SortService(_sortDisk, new[] { LiteDB.Query.Ascending }, _header.Pragmas))
            {
                IEnumerable<KeyValuePair<BsonValue, PageAddress>> Keys()
                {
                    foreach (var node in indexer.FindAll(index, LiteDB.Query.Ascending))
                    {
                        yield return new KeyValuePair<BsonValue, PageAddress>(node.Key, node.Position);
                        snapshot.Safepoint();
                    }
                }
                // A proven scalar member path emits exactly one unchanged value per
                // document. Reuse its pages, including when LIMIT_SIZE leaves no room.
                sort.Insert(Keys());
                var previous = Enumerable.Repeat(index.Head, MAX_LEVEL_LENGTH).ToArray();
                foreach (var item in sort.Sort())
                {
                    var node = indexer.GetNode(item.Value);
                    for (byte level = 0; level < node.Levels; level++)
                    {
                        indexer.GetNode(previous[level]).SetNext(level, node.Position);
                        node.SetPrev(level, previous[level]);
                        previous[level] = node.Position;
                    }
                    snapshot.Safepoint();
                }
                for (byte level = 0; level < MAX_LEVEL_LENGTH; level++)
                {
                    indexer.GetNode(previous[level]).SetNext(level, index.Tail);
                    indexer.GetNode(index.Tail).SetPrev(level, previous[level]);
                }
            }
        }
    }
}
