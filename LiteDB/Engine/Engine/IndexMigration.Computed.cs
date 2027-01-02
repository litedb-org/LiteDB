using System;
using System.IO;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        private bool _committingComputedRebuild;
        private bool _computedRebuildPostponed;

        /// <summary>Computed indexes and date keys may be outdated, so queries do not use them.</summary>
        internal bool ComputedIndexesOutdated => !_header.Pragmas.ComputedKeysCurrent;

        /// <summary>
        /// Files of revision 1 or 2 are ordered by the current comparer, except for some dates; only keys that an index expression
        /// computes, and dates, can differ from what the engine computes now. The first writable open corrects them. When it
        /// cannot, the file opens as it is: queries do not use computed indexes, nor indexes with wrong dates, while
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
                var plan = this.PreflightIndexMigration(limitSize, computedOnly: true);
                _committingComputedRebuild = true;
                this.CommitIndexMigration(limitSize, plan);
                // A checkpoint that failed after the commit has stopped the engine; the open throws that next.
                _committingComputedRebuild = _state.Stopped;
            }
            // A read that fails here is postponed too, like a damaged page: the operation that needs the data
            // reads it again and reports the failure.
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
        /// Unless the caller passes a log that outlives the process, a checkpoint that stops for lack of space
        /// would leave a part of the rebuild in the data stream for good. Only a MemoryStream can reserve its
        /// space beforehand; there is no harmless way to find out what another stream can take.
        /// </summary>
        private void RequireRepeatableCheckpoint(long maximumLength)
        {
            var stream = _settings.DataStream;
            var log = _settings.LogStream;
            if (stream == null && log == null) return; // both are files
            var logInMemory = log == null || log is TempStream || log.GetType() == typeof(MemoryStream);
            if (logInMemory && stream?.GetType() != typeof(MemoryStream))
                throw new LiteException(0, "The rebuild could not be repeated after an interruption. Open the database " +
                    "once by its file name, or pass a log stream that is stored and kept like the data.");
            if (!(stream is MemoryStream memory)) return;
            // An encrypted file starts with one page for its salt.
            if (_settings.Password != null) maximumLength += Constants.PAGE_SIZE;
            lock (stream)
            {
                try
                {
                    // Refused by a stream over a caller's array. Contents, length and position stay.
                    if (memory.Capacity < maximumLength) memory.Capacity = checked((int)maximumLength);
                }
                catch (OutOfMemoryException ex)
                {
                    throw new LiteException(0, ex, "The data stream has no memory left for the rebuilt indexes.");
                }
            }
        }

        /// <summary>
        /// The rebuild itself stopped this engine. Damage, a full disk and a log that may not be created or
        /// cannot grow only prevent the rebuild, so the file can be opened again without it. A failed sync
        /// or a failing device must not be hidden.
        /// </summary>
        private bool CanOpenWithoutRebuild(Exception ex)
        {
            if (!_committingComputedRebuild) return false;
            _committingComputedRebuild = false;
            // The log writer wraps what is not an IOException, and a stopped engine wraps what stopped it.
            var cause = ex is IOException && ex.InnerException != null ? ex.InnerException : ex;
            if (WriteFailure.IsSync(ex) || WriteFailure.IsSync(cause)) return false;
            return ex is LiteException || cause is NotSupportedException ||
                WriteFailure.IsDiskFull(ex) || WriteFailure.IsDiskFull(cause) || WriteFailure.IsNotPermitted(ex) || WriteFailure.IsNotPermitted(cause);
        }

        private void PostponeComputedRebuild(Exception reason)
        {
            // Nothing was committed. Colliding unique keys, a full database or disk, or a damaged page must
            // not take away a file that opened before: its owner can still read, repair and rebuild it.
            _computedRebuildPostponed = true;
            Reachability.Sometimes("situation:computed-index-rebuild-postponed");
            WarnComputedRebuildPostponed(reason);
        }

        internal static void WarnComputedRebuildPostponed(Exception reason) =>
            EngineDiagnostics.Warn("Indexes of this database can hold outdated keys and could not be rebuilt; " +
                "queries scan documents instead of using such an index: " + reason.Message);
    }
}
