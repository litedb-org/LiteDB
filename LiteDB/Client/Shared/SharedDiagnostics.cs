using System;
using System.Diagnostics.Tracing;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// Diagnostic events of Shared mode on the <c>LiteDB.Shared</c> event source. They report
    /// conditions that are not errors of the call that met them, so nothing is thrown for them.
    /// Event ids are stable; the linger events use 1 and 2. Events 5 and 6 are raised for every connection type.
    /// </summary>
    [EventSource(Name = "LiteDB.Shared")]
    internal sealed partial class SharedDiagnostics : EventSource
    {
        internal static readonly SharedDiagnostics Log = new SharedDiagnostics();

        private SharedDiagnostics() { }

        /// <summary>
        /// <c>Dispose</c> waited its bound for the connection's own writer work (a releasing tenure,
        /// an acquisition giving its references back) and returned without it. The participant
        /// stays attached until that work ends; the final close then runs on its thread. An
        /// in-process Direct open is refused meanwhile, a Shared open attaches to the participant.
        /// </summary>
        [Event(3, Level = EventLevel.Warning,
            Message = "Dispose of a Shared connection to {0} stopped waiting after {1} ms; its close continues on another thread of this process")]
        public void DisposeCloseOverdue(string fileName, long waitedMilliseconds) => this.WriteEvent(3, fileName, waitedMilliseconds);

        /// <summary>Report an overdue close. Reporting itself never throws.</summary>
        [NonEvent]
        internal static void CloseOverdue(string fileName, TimeSpan waited)
        {
            try { Log.DisposeCloseOverdue(fileName ?? "", (long)waited.TotalMilliseconds); }
            catch (Exception) { /* Diagnostics are best effort; Dispose must still not throw. */ }
        }

        /// <summary>
        /// <c>LiteDatabase.Dispose</c> waited its bound (the same 10 s) for a transaction handle call
        /// still executing on another thread, for example a lazy input or a custom stream that does
        /// not return, and returned without it. Raised for every connection type. The engine stays
        /// open under the call; when the call returns, a background thread rolls its handle back
        /// and releases the engine. A later <c>Dispose</c> waits for that thread within the bound.
        /// </summary>
        [Event(5, Level = EventLevel.Warning,
            Message = "Dispose of the database {0} stopped waiting after {1} ms for a transaction handle call that is still executing; the close continues on another thread when the call returns")]
        public void DisposeHandleCallOverdue(string fileName, long waitedMilliseconds) => this.WriteEvent(5, fileName, waitedMilliseconds);

        /// <summary>Report an overdue handle call at database close. Reporting itself never throws.</summary>
        [NonEvent]
        internal static void HandleCallOverdue(string fileName, TimeSpan waited)
        {
            try { Log.DisposeHandleCallOverdue(fileName ?? "", (long)waited.TotalMilliseconds); }
            catch (Exception) { /* Diagnostics are best effort; Dispose must still not throw. */ }
        }

        /// <summary>
        /// The automatic checkpoint at the end of a call failed, for example on a full disk. The call itself
        /// succeeded and its commit, if any, is saved in the log file, so nothing is thrown for it. A Direct database is
        /// stopped by most of these failures and throws the cause from its next call; a Shared connection
        /// recovers the log with its next call. Raised for every connection type, on the thread of the call:
        /// a listener must not use the database from its callback.
        /// </summary>
        [Event(6, Level = EventLevel.Warning,
            Message = "The automatic checkpoint of {0} failed; its log file stays until a checkpoint succeeds: {1}: {2}")]
        public void AutomaticCheckpointFailed(string fileName, string exceptionType, string message) =>
            this.WriteEvent(6, fileName, exceptionType, message);

        /// <summary>Report a failed automatic checkpoint. Reporting itself never throws.</summary>
        [NonEvent]
        internal static void CheckpointFailed(string fileName, Exception error)
        {
            try { Log.AutomaticCheckpointFailed(fileName ?? "", error.GetType().FullName, error.Message ?? ""); }
            catch (Exception) { /* Diagnostics are best effort; the call must still report its commit. */ }
        }
    }
}
