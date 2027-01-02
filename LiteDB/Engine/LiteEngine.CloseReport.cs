using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        // What ended this engine's close checkpoint, if anything did.
        private Exception _closeCheckpointFailure;

        // What stopped the engine before its close, and what its teardown threw then.
        private List<Exception> _stopErrors;

        // The log had content when the engine gave it back: commits, or what the next open needs to repair the header.
        private bool _logLeft;

        // The teardown after a failure ended, or this engine was disposed from inside it before.
        private const int DisposedMeanwhile = 1, TeardownEnded = 2;
        private int _stopTeardown;

        /// <summary>CHECKPOINT = 0: a close leaves the log in place by the user's choice. Nobody chooses to lose one in memory.</summary>
        internal bool CheckpointOff => _header != null && _header.Pragmas.Checkpoint <= 0 && !_settings.CheckpointEachCommit &&
            _disk?.CommitsEndWithEngine != true;

        /// <summary>What failed first: a stopped engine answers later calls with an error around that one.</summary>
        internal Exception StopCause
        {
            get
            {
                var cause = _state.WriteFailure?.Cause ?? _state.Failure;
                return cause?.GetType() == typeof(IOException) && cause.InnerException is IOException inner ? inner : cause;
            }
        }

        /// <summary>A rebuild opens the engine again, perhaps in several tries: what an earlier close left is not this one's.</summary>
        private void ForgetEarlierClose()
        {
            _closeCheckpointFailure = null;
            _stopErrors = null;
            _logLeft = false;
            Interlocked.Exchange(ref _stopTeardown, 0);
        }

        /// <summary>A write of another thread failed after this close began: it ran no checkpoint, like after an earlier failure.</summary>
        private void NoteLateStop(List<Exception> errors)
        {
            if (_stopErrors == null && errors.Count == 0 && this.StopCause is Exception late) _stopErrors = new List<Exception> { late };
        }

        /// <summary>The state a close report needs, taken when nothing but the files is left to close.</summary>
        private void NoteLogBeforeClose()
        {
            // An open after a rebuild can fail before it has a disk service: _disk is still the closed one then.
            var disk = _disk == null ? null : _state?.Disk;
            try { _logLeft = disk != null && (disk.LogIsVolatile ? disk.GetFileLength(FileOrigin.Log) > 0 : disk.LogHoldsAnything()); }
            catch (Exception) { _logLeft = true; }
        }

        /// <summary>
        /// Report what an ordinary close of this engine returned: nobody gets it as an exception (#3047). A close that
        /// is not <paramref name="final"/> ends one Shared call: its failed checkpoint was an automatic one.
        /// </summary>
        /// <returns>True if event 7 reports it.</returns>
        internal bool ReportClose(List<Exception> errors, bool final = true) =>
            errors.Count != 0 && CloseReports.Add(_settings, errors, _closeCheckpointFailure, !final, _logLeft);

        /// <summary>A rebuild ends because its own close failed. The caller gets that error, but not what became of the log.</summary>
        private void ReportRefusedRebuild(List<Exception> errors)
        {
            var reported = this.ReportClose(errors);
#if NET8_0_OR_GREATER
            // The final close of the Shared connection finds the same failure: still one report.
            if (_settings.CoordinationSignals is SharedMemoryReaderTable table) table.CoreClosed(this.StopCause, errors, reported);
#endif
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
            if (errors.Count == 0 && _stopErrors == null && _state.Stopped &&
                Interlocked.CompareExchange(ref _stopTeardown, DisposedMeanwhile, 0) == 0) return;
            var stop = _stopErrors;
            if (stop == null) this.ReportClose(errors);
            else if (CloseReports.Flatten(stop).Count > 1 || CloseReports.Flatten(errors).Count != 0 ||
                (_logLeft && !this.CheckpointOff && !_settings.ReadOnly && !_settings.ReadOnlyStorage))
            {
                CloseReports.Add(_settings, errors, logLeft: _logLeft, earlier: stop);
            }
        }

        private List<Exception> CloseOwned(Exception ex)
        {
            var tc = new TryCatch(ex);

            tc.Catch(() => _monitor?.Dispose());

            // Read-only opens and storage that cannot be written cannot take the mark:
            // marking would journal the header into a caller's writable log.
            if (tc.InvalidDatafileState && !_settings.ReadOnlyStorage && !_settings.ReadOnly)
            {
                Reachability.Sometimes("maintenance:invalid-datafile-state-close");
                // Keep the data writer alive until the recovery marker is durable.
                tc.Catch(() => _disk?.MarkAsInvalidState());
            }

            this.NoteLogBeforeClose();
            // close disks streams
            tc.Catch(() => _disk?.Dispose());

            // close sort disk service
            tc.Catch(() => _sortDisk?.Dispose());

            // close engine lock service
            tc.Catch(() => _locker?.Dispose());

            _stopErrors = tc.Exceptions;
            _sharedAdmission?.Dispose();
            // A Dispose from inside this teardown could not wait for it. Its report is due now, but not here: the call
            // that failed may still hold locks.
            if (Interlocked.Exchange(ref _stopTeardown, TeardownEnded) == DisposedMeanwhile)
                CloseReports.RaiseLater(() => this.ReportDispose(new List<Exception>()));
            return tc.Exceptions;
        }
    }
}
