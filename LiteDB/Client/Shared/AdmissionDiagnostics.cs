using System;
using System.Collections.Concurrent;
using System.Diagnostics.Tracing;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// Diagnostic events of database admission on the <c>LiteDB.Admission</c> event source. Event ids are stable.
    /// Each warning is also written with <see cref="System.Diagnostics.Trace.TraceWarning(string, object[])"/>.
    /// </summary>
    [EventSource(Name = "LiteDB.Admission")]
    internal sealed class AdmissionDiagnostics : EventSource
    {
        internal static readonly AdmissionDiagnostics Log = new AdmissionDiagnostics();
        private static readonly ConcurrentDictionary<string, byte> Reported = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        private AdmissionDiagnostics() { }

        /// <summary>
        /// A database file was opened without native admission: its storage cannot hold it and the connection
        /// opted in (Admission=unsafe-shared-storage), or the platform has no native lock support (reason
        /// "platform"). Other processes, hosts or VMs that open the same file are not kept out. Raised once per
        /// process per file.
        /// </summary>
        [Event(1, Level = EventLevel.Warning,
            Message = "The database {0} was opened without native admission on {1} storage ({2}): {3}. Other processes, hosts or VMs that open it are not kept out (docs/storage-support.md)")]
        public void OpenedWithoutAdmission(string fileName, string storageClass, string fileSystem, string reason) =>
            this.WriteEvent(1, fileName, storageClass, fileSystem, reason);

        /// <summary>Report an open without native admission, once per process per file. Reporting never throws.</summary>
        [NonEvent]
        internal static void UnsafeStorage(string fileName, string storageClass, string fileSystem, string reason)
        {
            try
            {
                if (!Reported.TryAdd(fileName ?? "", 0)) return;
#if DEBUG || TESTING
                Reports?.Invoke(fileName, storageClass, fileSystem, reason);
#endif
                Log.OpenedWithoutAdmission(fileName ?? "", storageClass ?? "", fileSystem ?? "", reason ?? "");
                // Also on System.Diagnostics.Trace, which needs no listener setup and works under Native AOT,
                // where EventSource support is off by default.
                System.Diagnostics.Trace.TraceWarning(
                    "LiteDB: the database {0} was opened without native admission on {1} storage ({2}): {3}. " +
                    "Other processes, hosts or VMs that open it are not kept out (docs/storage-support.md).",
                    fileName ?? "", storageClass ?? "", fileSystem ?? "", reason ?? "");
            }
            catch (Exception) { /* Diagnostics are best effort. */ }
        }

#if DEBUG || TESTING
        /// <summary>Test observer: every report that passed the once-per-file filter.</summary>
        internal static Action<string, string, string, string> Reports;
#endif
    }
}
