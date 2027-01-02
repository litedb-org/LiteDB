using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using LiteDB.Engine;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// Diagnostic events of Shared mode on the <c>LiteDB.Shared</c> event source. They report
    /// conditions that are not errors of the call that met them, so nothing is thrown for them.
    /// Event ids are stable; the linger events use 1 and 2. Events 5 to 7 are raised for every connection type.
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
        internal static void CheckpointFailed(EngineSettings settings, Exception error)
        {
            try { ListenerScope.Run(settings, checkpoint: true, () => Log.AutomaticCheckpointFailed(settings.Filename ?? "", error.GetType().FullName, error.Message ?? "")); }
            catch (Exception) { /* Diagnostics are best effort; the call must still report its commit. */ }
        }

        /// <summary>
        /// Closing the database files failed, for example the final checkpoint on a full disk or a sync.
        /// <c>Dispose</c> ran every other close step and returned without an exception (#3047).
        /// <paramref name="log"/> is one of <see cref="CloseFailedLog"/>: with "kept" the commits are in the log
        /// file, and a copy of the data file alone may miss them. An earlier failure that stopped the engine counts
        /// too: no checkpoint may follow it. Raised for every connection type after the close gave its locks back,
        /// on the thread of the <c>Dispose</c> that closes the files, before it returns. Without such a thread
        /// (nobody disposed the database, or Dispose stopped waiting, events 3 and 5) a background thread raises it.
        /// Also raised when a Shared call or open could not close the engine it used itself. What a
        /// listener of this event does with the database it was told about raises neither it nor event 6 (<see cref="ListenerScope"/>).
        /// </summary>
        [Event(7, Level = EventLevel.Warning,
            Message = "Closing {0} failed: {1}: {2} (log: {3})")]
        public void CloseFailed(string fileName, string exceptionType, string message, string log) =>
            this.WriteEvent(7, fileName, exceptionType, message, log);

        /// <summary>
        /// Report a failed close: the type of its first failure and every message. May throw, as every write
        /// of an event may; only <see cref="CloseReports"/> calls it, which ends that.
        /// </summary>
        [NonEvent]
        internal static void CloseFailure(EngineSettings settings, List<Exception> failures, string log) =>
            ListenerScope.Run(settings, checkpoint: false, () => Log.CloseFailed(settings.Filename ?? "", failures[0].GetType().FullName,
                string.Join("; ", failures.Select(failure => failure.Message).Distinct()), log));
    }
}
