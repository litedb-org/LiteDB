using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        /// <summary>
        /// A file whose header has a damaged collation or collection list cannot be opened, so it cannot get the mark that starts
        /// AutoRebuild on the next open. Rebuild it in this one.
        /// </summary>
        private DiskService OpenDisk()
        {
            try
            {
                return new DiskService(_settings, _state, MEMORY_SEGMENT_SIZES);
            }
            catch (LiteException ex) when (_settings.AutoRebuild && !_settings.ReadOnly && !_settings.ReadOnlyStorage &&
                _settings.DataStream == null && ex.Data[HeaderPage.CollationDataKey] is string collation &&
                (collation.Length > 0 || _settings.Collation != null))
            {
                // Announce replacement before checking the external leases, as for a marked file
                using var structural = new StructuralScope(_settings.CoordinationSignals);

                if (_settings.AutoRebuildAllowed?.Invoke() == false) throw;

                // Refuse everything that would refuse the rebuilt file before the original is replaced
                if (collation.Length > 0) this.EnsureSameCollation(collation);

                using (_settings.CreateDataFactory().GetStream(true, false)) { }

                // The rebuild keeps the log as a backup.
                var log = FileHelper.GetLogFile(_settings.Filename);
                if (_settings.LogStream == null && File.Exists(log)) LiteDB.Client.Shared.DatabaseFileRights.Narrow(log, _settings.Filename);

                this.Recovery(collation.Length > 0 ? new Collation(collation) : _settings.Collation);

                _admittedFile = _sharedAdmission?.FileKey;

                return new DiskService(_settings, _state, MEMORY_SEGMENT_SIZES);
            }
        }

        /// <summary>
        /// The rebuild of a marked file needs it alone. While another connection of one-file Shared uses it, the file is
        /// opened as it is, and a later open rebuilds it.
        /// </summary>
        private bool TryMaintainAlone(out IDisposable maintenance)
        {
            maintenance = null;
            try { maintenance = _settings.SharedMaintenance?.Invoke(); }
            catch (InvalidOperationException) { return false; }
            return true;
        }

        private void EnsureSameCollation(string stored)
        {
            if (_settings.Collation != null && _settings.Collation.ToString() != stored)
            {
                throw new LiteException(0, $"Datafile collation '{stored}' is different from engine settings. Use Rebuild database to change collation.");
            }
        }

        /// <summary>
        /// Recovery datafile using a rebuild process. Run only on "Open" database
        /// </summary>
        private void Recovery(Collation collation)
        {
            // run build service
            var rebuilder = new RebuildService(_settings);
            var options = new RebuildOptions
            {
                Collation = collation,
                Password = _settings.Password,
                IncludeErrorReport = true,
                LostIndexes = new Dictionary<(string, string), FileReaderError>()
            };

            // run rebuild process
            rebuilder.Rebuild(options, collation);
        }
    }
}
