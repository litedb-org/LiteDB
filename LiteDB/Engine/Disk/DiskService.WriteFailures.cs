using System;
using System.IO;

namespace LiteDB.Engine
{
    internal partial class DiskService
    {
        /// <summary>
        /// Record a write or sync failure before the stop it causes. walKept counts whatever the log
        /// file holds, not only the WAL's frames: an outstanding header journal is kept like the WAL.
        /// </summary>
        internal void RecordWriteFailure(string operation, Exception error)
        {
            bool walKept;
            try { walKept = this.LogHoldsAnything(); }
            catch (Exception) { walKept = true; }
            _state.RecordWriteFailure(new WriteFailure(operation, error, walKept));
        }

        /// <summary>
        /// The log file holds something recovery may need: WAL frames, an outstanding header journal, a
        /// legacy header backup (a conversion's, after its drain emptied the WAL).
        /// </summary>
        internal bool LogHoldsAnything()
        {
            var raw = _writer.IsValueCreated ? (_writer.Value as ChecksummedWalStream)?.RawStream ?? _writer.Value : null;
            return this.GetFileLength(FileOrigin.Log) > 0 || _checksums.JournalBytes != 0 || (raw?.Length ?? 0) > 0;
        }

        /// <summary>
        /// For an exception filter around a WAL batch write: the failure is the log file's, unless a
        /// deeper failure named another. An engine that already stopped throws its stop error, which
        /// names nothing. Lets the failure pass.
        /// </summary>
        internal bool NameLogWriteFailure(Exception error)
        {
            if (!_state.Stopped) WriteFailure.InFile(error, FileOrigin.Log);
            return false;
        }

        /// <summary>
        /// A commit failed: nothing may be written after it. Returns whether the caller must finish the stop
        /// once it has released its locks.
        /// </summary>
        internal bool BeginStopAfterCommitFailure(Exception error)
        {
            if (error is IOException) this.RecordWriteFailure("A commit", error);
            return _state.BeginStop(error);
        }

        /// <summary>
        /// The engine stopped while the caller waited for a lock: what it has just read from memory can be what a
        /// failed commit or checkpoint left there. An engine that a Dispose closes passes.
        /// </summary>
        internal void ThrowIfStopped() => _state.ThrowIfStopped();

        /// <summary>
        /// A transaction that a Dispose cut off could not be rolled back: as for any other failed
        /// rollback, nothing may be written after it. On a closing engine this only records a failed write.
        /// </summary>
        internal void StopAfterRollbackFailure(Exception error) => _state.StopAfter("A rollback", error);

        /// <summary>See <see cref="EngineState.Closing"/>.</summary>
        internal bool EngineClosing => _state.Closing;

        /// <summary>See <see cref="EngineState.RequireNoWriteFailure"/>.</summary>
        internal void RequireNoWriteFailure()
        {
            _state.ThrowIfStopped();
            _state.RequireNoWriteFailure();
        }
    }
}
