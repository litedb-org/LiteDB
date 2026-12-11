#if NET8_0_OR_GREATER
using System;
using System.Diagnostics.Tracing;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// Diagnostic events of mapped Shared mode, on the <c>LiteDB.Shared</c> event source.
    /// <c>Dispose</c> never throws because the checkpoint it runs for an idle participant
    /// failed; a non-empty <c>-log</c> after the last <c>Dispose</c> is the exact signal, and
    /// this event carries the cause.
    /// </summary>
    [EventSource(Name = "LiteDB.Shared")]
    internal sealed class SharedDiagnostics : EventSource
    {
        internal static readonly SharedDiagnostics Log = new SharedDiagnostics();

        private SharedDiagnostics() { }

        /// <summary>
        /// The checkpoint that completes the data file when the last connection of a process
        /// is disposed (or the truncation of the WAL the last process leaves behind) failed.
        /// The WAL stays authoritative and the next open recovers it.
        /// </summary>
        [Event(1, Level = EventLevel.Warning, Message = "Idle checkpoint of {0} failed: {1}: {2}")]
        public void IdleCheckpointFailed(string fileName, string exceptionType, string message) =>
            this.WriteEvent(1, fileName, exceptionType, message);

        /// <summary>Report a caught failure. Reporting itself never throws.</summary>
        [NonEvent]
        internal static void Failed(string fileName, Exception error)
        {
            try { Log.IdleCheckpointFailed(fileName ?? "", error.GetType().FullName, error.Message ?? ""); }
            catch (Exception) { /* Diagnostics are best effort; Dispose must still not throw. */ }
        }
    }
}
#endif
