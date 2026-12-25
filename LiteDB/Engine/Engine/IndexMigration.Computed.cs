using System;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        private bool _committingComputedRebuild;
        private bool _computedRebuildPostponed;

        /// <summary>Computed indexes may hold outdated keys, so queries do not use them.</summary>
        internal bool ComputedIndexesOutdated => !_header.Pragmas.ComputedKeysCurrent;

        /// <summary>
        /// Files of revision 1 are ordered by the current comparer; only keys that an index expression
        /// computes can differ from what the engine computes now. The first writable open regenerates
        /// them. When it cannot, the file opens as it is: queries do not use computed indexes while
        /// <see cref="EnginePragmas.ComputedKeysCurrent"/> is false, and the next open tries again.
        /// </summary>
        private void RebuildComputedIndexes()
        {
            this.ValidateLegacyCollation();
            // Stay as is through EnginePragmas.ComputedKeysCurrent; a read-only open needs no migration.
            if (_settings.ReadOnly || _settings.ReadOnlyStorage ||
                _settings.ComputedIndexRebuildPostponed || _computedRebuildPostponed) return;

            // A limit left in the connection string by an earlier migration must not refuse this file.
            var limitSize = _settings.IndexMigrationLimitSize;
            if (limitSize <= _header.Pragmas.LimitSize ||
                limitSize < ((long)_header.LastPageID + 1) * Constants.PAGE_SIZE) limitSize = null;

            try
            {
                var collections = this.PreflightIndexMigration(limitSize, computedOnly: true);
                _committingComputedRebuild = true;
                this.CommitIndexMigration(limitSize, collections);
                _committingComputedRebuild = false;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException) && !_state.Stopped && !_state.Disposed)
            {
                _committingComputedRebuild = false;
                this.PostponeComputedRebuild(ex);
            }
        }

        /// <summary>Reads what the rebuild will walk, so that damage is found before anything is written.</summary>
        private void PreflightComputedCollection(Snapshot snapshot, IndexService indexer)
        {
            // Rewriting this collection page would drop metadata of its other vector indexes.
            snapshot.CollectionPage.ThrowIfDamagedVectorMetadata(snapshot.CollectionName);
            foreach (var primary in indexer.FindAll(snapshot.CollectionPage.PK, LiteDB.Query.Ascending))
            {
                foreach (var _ in indexer.GetNodeList(primary.Position)) { }
                snapshot.Safepoint();
            }
        }

        /// <summary>
        /// The rebuild itself stopped this engine. Damage and a full disk only prevent the rebuild, so the
        /// file can be opened again without it. A failed sync or a failing device must not be hidden.
        /// </summary>
        private bool CanOpenWithoutRebuild(Exception ex)
        {
            if (!_committingComputedRebuild) return false;
            _committingComputedRebuild = false;
            return ex is LiteException || (WriteFailure.IsDiskFull(ex) && !WriteFailure.IsSync(ex));
        }

        private void PostponeComputedRebuild(Exception reason)
        {
            // Nothing was committed. Colliding unique keys, a full database or disk, or a damaged page must
            // not take away a file that opened before: its owner can still read, repair and rebuild it.
            _computedRebuildPostponed = true;
            Reachability.Sometimes("situation:computed-index-rebuild-postponed");
            EngineDiagnostics.Warn("The computed indexes of this database are outdated and could not be rebuilt; " +
                "queries scan documents instead of using them: " + reason.Message);
        }
    }
}
