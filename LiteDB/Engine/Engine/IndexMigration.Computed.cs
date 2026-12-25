using System;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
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
            if (_settings.ReadOnly || _settings.ReadOnlyStorage || _settings.ComputedIndexRebuildPostponed) return;

            // A limit left in the connection string by an earlier migration must not refuse this file.
            var limitSize = _settings.IndexMigrationLimitSize;
            if (limitSize <= _header.Pragmas.LimitSize ||
                limitSize < ((long)_header.LastPageID + 1) * Constants.PAGE_SIZE) limitSize = null;

            try
            {
                this.PreflightIndexMigration(limitSize, computedOnly: true);
                this.CommitIndexMigration(limitSize, computedOnly: true);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException) && !_state.Stopped && !_state.Disposed)
            {
                // Nothing was committed. Colliding unique keys, a full database or a damaged page must not
                // take away a file that opened before: its owner can still read, repair and rebuild it.
                Reachability.Sometimes("situation:computed-index-rebuild-postponed");
                EngineDiagnostics.Warn("The computed indexes of this database are outdated and could not be rebuilt; " +
                    "queries scan documents instead of using them: " + ex.Message);
            }
        }
    }
}
