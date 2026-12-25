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

                this.Recovery(collation.Length > 0 ? new Collation(collation) : _settings.Collation);

                return new DiskService(_settings, _state, MEMORY_SEGMENT_SIZES);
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
                IncludeErrorReport = true
            };

            // run rebuild process
            rebuilder.Rebuild(options);
        }
    }
}
