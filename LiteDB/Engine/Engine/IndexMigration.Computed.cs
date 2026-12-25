using System;
using System.IO;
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
        /// The log of a caller stream can exist in memory only. A checkpoint that stops for lack of space
        /// would then leave a part of the rebuild for good. So write to the end that the rebuild can reach
        /// before anything else is written; setting the length alone reserves no space on a disk.
        /// </summary>
        private void RequireGrowingDataStream(long maximumLength)
        {
            var stream = _settings.DataStream;
            if (stream == null) return;
            // An encrypted file starts with one page for its salt.
            if (_settings.Password != null) maximumLength += Constants.PAGE_SIZE;
            lock (stream)
            {
                var length = stream.Length;
                if (maximumLength <= length) return;
                var position = stream.Position;
                stream.SetLength(length); // a stream without this operation could not be restored
                try
                {
                    var zeros = new byte[Constants.PAGE_SIZE];
                    stream.Position = length;
                    for (var left = maximumLength - length; left > 0; left -= zeros.Length)
                        stream.Write(zeros, 0, (int)Math.Min(left, zeros.Length));
                    stream.Flush();
                }
                catch (OutOfMemoryException ex)
                {
                    throw new LiteException(0, ex, "The data stream has no memory left for the rebuilt indexes.");
                }
                finally
                {
                    stream.SetLength(length);
                    stream.Position = position;
                }
            }
        }

        /// <summary>
        /// The rebuild itself stopped this engine. Damage, a full disk and a log that may not be created or
        /// cannot grow only prevent the rebuild, so the file can be opened again without it. A failed sync or a failing device must not be hidden.
        /// </summary>
        private bool CanOpenWithoutRebuild(Exception ex)
        {
            if (!_committingComputedRebuild) return false;
            _committingComputedRebuild = false;
            // The commit is in a log that only this engine had, and its checkpoint may have begun to overwrite.
            if (_settings.DataStream != null && _settings.LogStream == null && !this.ComputedIndexesOutdated) return false;
            // The log writer wraps what is not an IOException.
            var cause = ex is IOException && ex.InnerException != null ? ex.InnerException : ex;
            if (WriteFailure.IsSync(ex) || WriteFailure.IsSync(cause)) return false;
            return ex is LiteException || cause is NotSupportedException ||
                WriteFailure.IsDiskFull(ex) || WriteFailure.IsNotPermitted(ex) || WriteFailure.IsNotPermitted(cause);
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
            EngineDiagnostics.Warn("The computed indexes of this database are outdated and could not be rebuilt; " +
                "queries scan documents instead of using them: " + reason.Message);
    }
}
