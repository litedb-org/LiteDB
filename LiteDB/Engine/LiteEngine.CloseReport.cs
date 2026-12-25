using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB.Client.Shared;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        // What ended this engine's close checkpoint, if anything did.
        private Exception _closeCheckpointFailure;

        // What stopped the engine before its close, and what its teardown threw then.
        private List<Exception> _stopErrors;

        // The log had content when the engine gave it back.
        private bool _logLeft;

        /// <summary>The state a close report needs, taken when nothing but the files is left to close.</summary>
        private void NoteLogBeforeClose()
        {
            try { _logLeft = _disk != null && _disk.GetFileLength(FileOrigin.Log) > 0; }
            catch (Exception) { _logLeft = true; }
        }

        /// <summary>
        /// Report what an ordinary close of this engine returned: nobody gets it as an exception (#3047). A close that
        /// is not <paramref name="final"/> ends one Shared call: its failed checkpoint was an automatic one.
        /// </summary>
        internal void ReportClose(List<Exception> errors, bool final = true)
        {
            if (errors.Count != 0) CloseReports.Add(_settings, errors, _closeCheckpointFailure, !final, _logLeft);
        }

        /// <summary>
        /// Report the close that a Dispose of this engine ran, or found done. A failure that stopped the engine left
        /// the log as it was, and no checkpoint may follow it: if the log has content, this Dispose did not leave a
        /// complete data file either, although nothing failed now.
        /// </summary>
        private void ReportDispose(List<Exception> errors)
        {
            // The caller of a rebuild gets its result or its error. Its unfinished file is no database of theirs.
            if (_settings.RebuildCandidate) return;
            var stop = _stopErrors;
            if (stop == null) this.ReportClose(errors);
            else if (CloseReports.Flatten(stop).Count > 1 || errors.Count != 0 ||
                (_logLeft && !_settings.ReadOnly && !_settings.ReadOnlyStorage))
            {
                CloseReports.Add(_settings, stop.Concat(errors), volatileLogLeft: _logLeft);
            }
        }
    }
}
