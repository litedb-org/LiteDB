#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    // The report of a final close without linger (#3047). With linger on, events 1 and 2 report it.
    internal sealed partial class SharedMemoryReaderTable
    {
        // What ended the last writable engine of this process, until a later open recovered it.
        private readonly object _failureGate = new object();
        private List<Exception> _coreFailures;
        private bool _coreFailureReported;

        /// <summary>CHECKPOINT = 0, as the last engine of this process saw it: the log is left by the user's choice.</summary>
        internal volatile bool CheckpointOff;

        /// <summary>
        /// The final close found the unfinished work of a writer that failed, was killed or ended early. It ran no
        /// checkpoint: that work is for the next opener to repair.
        /// </summary>
        internal volatile bool FinalCloseRefused;

        /// <summary>A writable engine of this process closed.</summary>
        /// <param name="stop">The failure that stopped it before, if one did. Its caller got that error.</param>
        /// <param name="errors">What the close returned.</param>
        /// <param name="reported">Event 7 reported those errors.</param>
        internal void CoreClosed(Exception stop, List<Exception> errors, bool reported)
        {
            if (stop == null && errors.Count == 0) return;
            using (UninterruptedLock.Enter(_failureGate))
            {
                _coreFailures = stop == null ? errors : new[] { stop }.Concat(errors).ToList();
                _coreFailureReported = reported;
            }
        }

        private void CoreRecovered()
        {
            using (UninterruptedLock.Enter(_failureGate))
            {
                _coreFailures = null;
                _coreFailureReported = false;
            }
        }

        private void ReportFinalClose(Exception failure)
        {
            if (failure != null)
            {
                CloseReports.Add(Settings, new[] { failure });
                return;
            }
            if (!FinalCloseRefused || !WritableFinalClose || CheckpointOff || !this.LogLeft()) return;
            List<Exception> causes;
            using (UninterruptedLock.Enter(_failureGate))
            {
                // One failure is one report, also if another connection of this process leaves later.
                if (_coreFailureReported) return;
                causes = _coreFailures;
            }
            if (causes == null || CloseReports.Flatten(causes).Count == 0) causes = new List<Exception> { SharedEngine.WriterEndedEarly() };
            CloseReports.Add(Settings, Array.Empty<Exception>(), earlier: causes);
        }

        private bool LogLeft()
        {
            try { return !Settings.SharedLogIsEmpty(); }
            catch (Exception) { return true; }
        }
    }
}
#endif
