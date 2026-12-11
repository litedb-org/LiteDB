#if NET8_0_OR_GREATER
using System;
using System.Diagnostics.Tracing;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// Diagnostic events of mapped Shared mode, raised only with Shared linger on, on the
    /// <c>LiteDB.Shared</c> event source. They say why the data file alone was not complete
    /// when a process closed its participant: <c>Dispose</c> never throws for that, and with
    /// linger on a non-empty <c>-log</c> after the last <c>Dispose</c> is the exact signal.
    /// With linger off nothing is raised and nothing is promised about that moment.
    /// Events are raised on the closing thread while the participant is closing: a listener
    /// must not open the same database from its callback.
    /// </summary>
    [EventSource(Name = "LiteDB.Shared")]
    internal sealed class SharedDiagnostics : EventSource
    {
        internal static readonly SharedDiagnostics Log = new SharedDiagnostics();

        private SharedDiagnostics() { }

        /// <summary>
        /// An exception ended the checkpoint that completes the data file: the idle checkpoint
        /// in <c>Dispose</c>, the final close, or the sweep after it. The WAL stays
        /// authoritative and the next open recovers it.
        /// </summary>
        [Event(1, Level = EventLevel.Warning, Message = "Idle checkpoint of {0} failed: {1}: {2}")]
        public void IdleCheckpointFailed(string fileName, string exceptionType, string message) =>
            this.WriteEvent(1, fileName, exceptionType, message);

        /// <summary>
        /// A close left WAL content behind without an error. <paramref name="reason"/> is one
        /// of <see cref="SharedIdleSkip"/>. Raised once, at the end of the close, and only when
        /// the content was this participant's to finish: it committed, or it was the last to leave.
        /// </summary>
        [Event(2, Level = EventLevel.Informational, Message = "Idle checkpoint of {0} not done: {1}")]
        public void IdleCheckpointSkipped(string fileName, string reason) => this.WriteEvent(2, fileName, reason);

        /// <summary>Report a caught failure. Reporting itself never throws.</summary>
        [NonEvent]
        internal static void Failed(string fileName, Exception error)
        {
            try { Log.IdleCheckpointFailed(fileName ?? "", error.GetType().FullName, error.Message ?? ""); }
            catch (Exception) { /* Diagnostics are best effort; Dispose must still not throw. */ }
        }

        /// <summary>Report WAL content a close left behind. Reporting itself never throws.</summary>
        [NonEvent]
        internal static void Skipped(string fileName, string reason)
        {
            try { Log.IdleCheckpointSkipped(fileName ?? "", reason); }
            catch (Exception) { /* Diagnostics are best effort; Dispose must still not throw. */ }
        }
    }

    /// <summary>The closed set of reasons of <see cref="SharedDiagnostics.IdleCheckpointSkipped"/>.</summary>
    internal static class SharedIdleSkip
    {
        /// <summary>Another process was attached when the last connection was disposed; it finishes the WAL when it leaves.</summary>
        internal const string PeerAttached = "peer-attached";
        /// <summary>The connection held no writer tenure it could enter without waiting, and the close was not alone.</summary>
        internal const string NoTenureNotAlone = "no-tenure-not-alone";
        /// <summary>Dispose was called from inside one of the connection's own calls, and the close was not alone.</summary>
        internal const string Reentrant = "reentrant";
        /// <summary>CHECKPOINT = 0: close checkpoints are disabled for this database.</summary>
        internal const string CheckpointDisabled = "checkpoint-disabled";
        /// <summary>The final close was alone and left storage as it was: uncertain fence, main mutex busy, or another file at the path.</summary>
        internal const string FinalCloseDeclined = "final-close-declined";
        /// <summary>A read-only participant left last. It never writes; the next writable open and close completes the file.</summary>
        internal const string ReadOnlyLastLeaver = "read-only-last-leaver";
        /// <summary>The sweep found another process attached (or one that appeared during it): the duty is that process's.</summary>
        internal const string SweepOwnedByOther = "sweep-owned-by-other";
        /// <summary>The bootstrap mutex stayed busy for the sweep's bound: its holder is attaching or sweeping.</summary>
        internal const string SweepTimeout = "sweep-timeout";
        /// <summary>Dispose stopped waiting for a writer tenure of its connection that was still releasing on its
        /// holder thread. The participant is not closed yet; its final close runs on that thread.</summary>
        internal const string TenureReleaseTimeout = "tenure-release-timeout";
    }
}
#endif
