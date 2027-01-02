using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using LiteDB.Vector;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        /// <summary>
        /// Validate everything a migration depends on and empty the WAL of a legacy file, before
        /// anything persistent changes. In two-file Shared a cached snapshot starts reads without the
        /// main mutex. The structural fence sends them back to it, so the readers of the WAL can only
        /// become fewer from here until it is empty: a read that starts during the validation cannot
        /// refuse the conversion, and short reads that follow each other without a gap cannot keep the
        /// file busy. A mapped table admits no such read before the open that converts has completed.
        /// A Shared call gives this open only a part of its wait and opens again after a pause without
        /// any lock (<see cref="ConversionWait"/>). Nothing found here outlives the open.
        /// </summary>
        private IndexMigrationPlan PrepareMigration(bool sole)
        {
            var signals = _settings.CoordinationSignals;
            using var fence = new StructuralScope(_disk.ChecksumsEnabled || signals is IWriteAdmissionSignals ? null : signals);

            // A drain that cannot run refuses the conversion below, after every document and unique
            // key was validated; in shared mode each operation retries while a lease lasts. Refuse
            // before validating when it is already known that the drain cannot run. Short reads
            // get a bounded time to finish.
            var wait = _settings.ConversionWait;
            if (!_disk.ChecksumsEnabled && _walIndex.DrainBlocked(sole, wait)) throw ReaderOpen();

            // Traverse links, never seek using the new comparer in an old skip list.
            // Inspect all structures and unique keys before any persistent mutation.
            this.ValidateLegacyCollation(migrating: true);
            if (!_disk.ChecksumsEnabled) IndexMigrationCapacity.ValidateLastPageID(_header, _disk.GetFileLength(FileOrigin.Data));
            var plan = this.PreflightIndexMigration(_settings.IndexMigrationLimitSize, computedOnly: false);

            // Conversion replaces the legacy WAL, so it must be drained completely first.
            // A lease-aware checkpoint skips or limits its work while other connections may
            // read the WAL; discarding what it left would lose committed transactions. A
            // refused conversion changes neither file; a drain trims partial pages first.
            if (!_disk.ChecksumsEnabled && !_walIndex.TryDrain(sole)) throw ReaderOpen();
            return plan;

            LiteException ReaderOpen()
            {
                if (wait != null) wait.ReaderOpen = true;
                return ConversionBlocked();
            }
        }

        /// <summary>
        /// Processes that wait to open the database watch its files (<see cref="LiteDB.Client.Shared.SharedOpenWait"/>).
        /// A conversion can sort for longer than their limit, and nobody else sees the file of that sort.
        /// </summary>
        private void ShowProgress()
        {
            try { System.IO.File.SetLastWriteTimeUtc(_settings.Filename, DateTime.UtcNow); }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException) { } // only the owner may
        }

        private void MigrateIndexOrdering()
        {
            if (_header.Pragmas.IndexOrderVersion == EnginePragmas.INDEX_ORDER_VERSION)
            {
                this.ValidateLegacyCollation();
                return;
            }
            if (_header.Pragmas.IndexesOrdered)
            {
                this.RebuildComputedIndexes();
                return;
            }

            if (_settings.ReadOnlyStorage && !_settings.ReadOnly) throw new ReadOnlyOpenRequiredException();
            if (_settings.ReadOnly)
            {
                // The stale ordering stays visible through EnginePragmas.IndexesOrdered;
                // queries then use full scans instead of seeking these indexes.
                if (_settings.LegacyIndexScan) return;
                Reachability.Sometimes("refusal:readonly-open-needs-index-migration");
                throw IndexMigrationRequired();
            }

            // Hold sole DMS across the complete legacy-WAL conversion, including
            // an initially empty WAL. A successful drain alone cannot protect the
            // subsequent Clear/EnableChecksums from a newly attaching process.
            using var conversion = !_disk.ChecksumsEnabled && _settings.CoordinationSignals is IWriteAdmissionSignals mapped
                ? mapped.TryEnterTruncate() : null;
            if (!_disk.ChecksumsEnabled && _settings.CoordinationSignals is IWriteAdmissionSignals && conversion == null)
                throw ConversionBlocked();
            // The lease proves this is the only process: no other one is attached or can attach
            // until it ends. This (bootstrap) core has no published registry, so the drain asks
            // for the readers of this process instead; one that stays open refuses the conversion.
            var sole = conversion != null;

            var plan = this.PrepareMigration(sole);
            _disk.TrimTrailingPages();
            if (!_disk.ChecksumsEnabled)
            {
                _walIndex.Clear();
                _disk.EnableChecksums(ref _header);
                _monitor.Dispose();
                _monitor = new TransactionMonitor(_header, _locker, _disk, _walIndex, _settings.TransactionPageLimit, _settings.TransactionOwner);
            }
            // Old binaries must reject even an unconfirmed migration WAL. The order
            // revision stays zero until the same transaction commits every index.
            _disk.PromoteFileFormat(HeaderPage.INDEX_FILE_VERSION);
            _header.EnsureVersion(HeaderPage.INDEX_FILE_VERSION);

            this.CommitIndexMigration(_settings.IndexMigrationLimitSize, plan);
        }

        private sealed class IndexMigrationPlan
        {
            /// <summary>The collections that have an index to rebuild.</summary>
            public readonly List<string> Collections = new List<string>();
            public readonly HashSet<string> IncompleteNodeLists = new HashSet<string>();
            public readonly HashSet<string> Vectors = new HashSet<string>();
        }

        /// <summary>
        /// Checks the structures, unique keys, key sizes and LIMIT_SIZE before anything is written, and returns
        /// what there is to rebuild.
        /// </summary>
        private IndexMigrationPlan PreflightIndexMigration(long? limitSize, bool computedOnly)
        {
            var plan = new IndexMigrationPlan();
            var capacity = new IndexMigrationCapacity(_header, limitSize);
            var validation = _monitor.GetTransaction(true, true, out _);
            try
            {
                foreach (var collection in _header.GetCollections())
                {
                    var snapshot = validation.CreateSnapshot(LockMode.Read, collection.Key, false);
                    var indexer = new IndexService(snapshot, _header.Pragmas.Collation, _disk.MAX_ITEMS_COUNT);
                    // indexes on member paths need this only if they hold outdated dates
                    var outdated = computedOnly ? this.FindStaleMemberPathKeys(snapshot, indexer, capacity, true, out _).Indexes : null;
                    // all keys of these are built again: nothing else can tell their nodes from those of the primary key
                    var shared = snapshot.CollectionPage.GetIndexesInPrimarySlot().Select(x => x.Name).ToArray();
                    var isShared = shared.Length > 0;
                    outdated?.UnionWith(shared);
                    if (computedOnly)
                    {
                        if (outdated.Count == 0 && snapshot.CollectionPage.GetCollectionIndexes()
                            .All(x => IndexExpressionIdentity.IsMemberPath(x.BsonExpr))) continue;
                        this.PreflightComputedCollection(snapshot, indexer);
                    }
                    plan.Collections.Add(collection.Key);
                    var indexNodes = 0L;
                    foreach (var index in snapshot.CollectionPage.GetCollectionIndexes())
                    {
                        ENSURE(index.HasValidUnique, "index '{0}' has an invalid unique flag", index.Name);

                        if (computedOnly && IndexExpressionIdentity.IsMemberPath(index.BsonExpr) && !outdated.Contains(index.Name)) continue;
                        if (index.IndexType != 0)
                        {
                            if (computedOnly) this.ValidateVectorMigration(snapshot, indexer, index, capacity);
                            continue;
                        }
                        var memberPath = IndexExpressionIdentity.IsMemberPath(index.BsonExpr);
                        if (memberPath)
                        {
                            // Its nodes are reused: reach each one now, not after the file was converted
                            foreach (var node in indexer.FindAll(index, LiteDB.Query.Ascending))
                            {
                                if (node.Slot != index.Slot) ENSURE(false, "index node {0} is in index '{1}', but belongs to slot {2}", node.Position, index.Name, node.Slot);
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
                                    if (index.Name == "_id")
                                    {
                                        // Also when a damaged slot leads to the bytes of the other document
                                        snapshot.GetPage<DataPage>(indexer.GetNode(previousNode).DataBlock.PageID).EnsureSeparateSegments();
                                    }

                                    // Two primary keys never share a document: one of them has a damaged address
                                    if (indexer.GetNode(previousNode).DataBlock == indexer.GetNode(item.Value).DataBlock)
                                    {
                                        ENSURE(false, "index nodes {0} and {1} lead to the same document", previousNode, item.Value);
                                    }

                                    Reachability.Sometimes("refusal:index-migration-duplicate-key");
                                    // The key of a postponed rebuild ends up in the trace log: do not show contents there.
                                    if (computedOnly) throw new LiteException(LiteException.INDEX_DUPLICATE_KEY,
                                        "Several keys of the unique index '{0}' of collection '{1}' are now equal.", index.Name, collection.Key);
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
                                    if (node.Slot != index.Slot) ENSURE(false, "index node {0} is in index '{1}', but belongs to slot {2}", node.Position, index.Name, node.Slot);
                                    indexNodes++;
                                    pages.Add(node.Position.PageID);
                                    snapshot.Safepoint();
                                }
                                capacity.AddOrdinaryIndex(maximumNodeBytes, pages.Count);
                            }
                        }
                    }
                    if (computedOnly)
                    {
                        if (isShared && this.HasIncompleteNodeLists(snapshot, indexer, capacity, 0, 0)) plan.IncompleteNodeLists.Add(collection.Key);
                        continue;
                    }
                    if (this.HasToRebuildVectorIndexes(snapshot, indexer, capacity)) plan.Vectors.Add(collection.Key);
                    this.FindStaleMemberPathKeys(snapshot, indexer, capacity, false, out var listedNodes);
                    if (this.HasIncompleteNodeLists(snapshot, indexer, capacity, indexNodes, listedNodes)) plan.IncompleteNodeLists.Add(collection.Key);
                }
                capacity.Validate(validation.CreateSnapshot(LockMode.Read, "$migration_capacity", false), _header);
                if (computedOnly && plan.Collections.Count != 0) this.RequireRepeatableCheckpoint(capacity.MaximumLength);
                return plan;
            }
            finally { _monitor.ReleaseTransaction(validation); }
        }

        /// <summary>Rebuilds the indexes and publishes the new revision in one transaction.</summary>
        private void CommitIndexMigration(long? limitSize, IndexMigrationPlan plan)
        {
            var computedOnly = _header.Pragmas.IndexesOrdered;
            this.BeginTrans();
            ExceptionDispatchInfo failure; // thrown after the catch block, see NestingGuard
            try
            {
                var transaction = _monitor.GetTransaction(true, false, out _);
                transaction.Pages.IndexMigrationLimitSize = limitSize;
                foreach (var collection in plan.Collections)
                {
                    var snapshot = transaction.CreateSnapshot(LockMode.Write, collection, false);
                    var indexer = new IndexService(snapshot, _header.Pragmas.Collation, _disk.MAX_ITEMS_COUNT);
                    if (plan.IncompleteNodeLists.Contains(collection)) this.RebuildNodeLists(snapshot, indexer);
                    this.ReorderMemberPathIndexes(snapshot, indexer, computedOnly);
                    var indexes = snapshot.CollectionPage.GetCollectionIndexes()
                        .Where(x => (computedOnly || x.IndexType == 0) && !IndexExpressionIdentity.IsMemberPath(x.BsonExpr))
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
                            this.DropIndex(collection, index.Name);
                            this.EnsureVectorIndex(collection, index.Name, index.Expression,
                                new VectorIndexOptions(index.Vector.Dimensions, index.Vector.Metric));
                        }
                    }
                    if (plan.Vectors.Contains(collection)) this.RebuildVectorIndexes(collection, snapshot);
                }
                transaction.Pages.Commit += header =>
                {
                    if (limitSize.HasValue)
                        header.Pragmas.Set(Pragmas.LIMIT_SIZE, limitSize.Value, true);
                    header.Pragmas.CompleteIndexMigration();
                };
                this.Commit();
                return;
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);

                // Never append rollback pages after a failed/torn migration write.
                // Fatal I/O closes the engine; the next open restores committed WAL.
                if (_state.Handle(ex) && !_state.Disposed)
                {
                    try { this.Rollback(); }
                    catch (Exception cleanup) { ex.Attach(SecondaryFailure.StatementRollback, cleanup); }
                }
            }

            failure.Throw();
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
            var utcDate = IndexDateKind.IsIrrelevant(index.BsonExpr);
            foreach (var primary in indexer.FindAll(snapshot.CollectionPage.PK, LiteDB.Query.Ascending))
            {
                var position = primary.Position;
                var dataBlock = primary.DataBlock;
                using (var reader = data.OpenReader(dataBlock, utcDate))
                {
                    var document = data.ReadDocument(reader, null, utcDate, dataBlock).GetValue();
                    var last = indexer.GetNodeList(position).Last();
                    foreach (var key in index.BsonExpr.GetIndexKeys(document, _header.Pragmas.Collation))
                        last = indexer.AddNode(index, key, dataBlock, last);
                }
                snapshot.Safepoint();
            }
            snapshot.ReleaseEmptyIndexPages(index);
            snapshot.CollectionPage.IsDirty = true;
        }

        internal static LiteException IndexMigrationRequired() => new LiteException(0,
            "Database index ordering/collation requires migration. " +
            "Open the database writable once to automatically rebuild its indexes, or set " +
            "`legacy index scan=true` (LegacyIndexScan), the default, on this read-only connection " +
            "to query it with full scans instead of its indexes.");

        private static LiteException ConversionBlocked() => new LiteException(LiteException.LOCK_TIMEOUT,
            "Cannot convert this legacy database while another connection may still read its log file. " +
            "LiteDB 5.x wrote it last, and the first writable open converts it, which needs the file alone. " +
            "Another process has it open in Shared mode (a read-only connection counts), a query result or snapshot of this " +
            "process is still open, or the reader registry cannot be inspected. Dispose the open results of this process. " +
            "Close the other connections in every process, or make the registry readable, and open it writable again. " +
            "Read-only connections can be opened again after that.");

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
                    index.BsonExpr.ExecuteScalar(data.ReadDocument(reader, null, false, dataBlock).GetValue(), _header.Pragmas.Collation);
                capacity.AddVectorDocuments(1, metadata.Dimensions);
                snapshot.Safepoint();
            }
        }

        private IEnumerable<KeyValuePair<BsonValue, PageAddress>> GetMigrationKeys(
            Snapshot snapshot, IndexService indexer, CollectionIndex index)
        {
            var data = new DataService(snapshot, _disk.MAX_ITEMS_COUNT);
            var utcDate = IndexDateKind.IsIrrelevant(index.BsonExpr);
            foreach (var node in indexer.FindAll(snapshot.CollectionPage.PK, LiteDB.Query.Ascending))
            {
                // Capture addresses before any safepoint can release this node.
                var position = node.Position;
                var dataBlock = node.DataBlock;
                using (var reader = data.OpenReader(dataBlock, utcDate))
                {
                    var document = data.ReadDocument(reader, null, utcDate, dataBlock).GetValue();
                    foreach (var key in this.EvaluateStored(index, dataBlock, () => index.BsonExpr.GetIndexKeys(document, _header.Pragmas.Collation).ToArray()))
                    {
                        if (!IndexNode.IsPossibleKey(key)) ENSURE(false, "document at {0} has {1} as key of index '{2}'", dataBlock, key, index.Name);

                        if (!IndexNode.IsValidKey(key))
                        {
                            Reachability.Sometimes("refusal:index-migration-invalid-key");
                            throw LiteException.InvalidIndexKey("Invalid key while migrating index " + index.Name + " of collection " + snapshot.CollectionName);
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
