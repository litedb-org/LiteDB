using System;
using System.Collections.Generic;
using System.IO;
using LiteDB.Client.Shared;
using LiteDB.Engine;

namespace LiteDB
{
    public partial class SharedEngine
    {
        /// <summary>What a final close reports when it met the unfinished work of a writer that nobody saw fail.</summary>
        internal static IOException WriterEndedEarly() => new IOException(
            "The final checkpoint did not run, because an earlier writer, in this or another process, failed, was killed or ended before it finished. The next open recovers the log file.");

        // CHECKPOINT = 0, as the last engine of this connection saw it: the log is left by the user's choice.
        private volatile bool _checkpointOff;

        private void NoteCheckpointPragma(LiteEngine core)
        {
            _checkpointOff = core.CheckpointOff;
#if NET8_0_OR_GREATER
            if (_readers is SharedMemoryReaders mapped && mapped.Table is SharedMemoryReaderTable table) table.CheckpointOff = _checkpointOff;
#endif
        }

        /// <summary>Report what closing an engine of this connection returned.</summary>
        private void ReportCore(LiteEngine core, List<Exception> errors, bool final)
        {
            var reported = core.ReportClose(errors, final);
            this.NoteCheckpointPragma(core);
#if NET8_0_OR_GREATER
            if (_readers is SharedMemoryReaders mapped && mapped.Table is SharedMemoryReaderTable table) table.CoreClosed(core.StopCause, errors, reported);
#endif
        }
    }
}
