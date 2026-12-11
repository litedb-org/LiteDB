using System;
using System.Diagnostics.Tracing;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// Diagnostic events of Shared mode on the <c>LiteDB.Shared</c> event source. They report
    /// conditions that are not errors of the call that met them, so nothing is thrown for them.
    /// Event ids are stable; the linger events use 1 and 2.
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
            Message = "Dispose of a Shared connection to {0} returned after {1} ms with its close still running on another thread of this process")]
        public void DisposeCloseOverdue(string fileName, long waitedMilliseconds) => this.WriteEvent(3, fileName, waitedMilliseconds);

        /// <summary>Report an overdue close. Reporting itself never throws.</summary>
        [NonEvent]
        internal static void CloseOverdue(string fileName, TimeSpan waited)
        {
            try { Log.DisposeCloseOverdue(fileName ?? "", (long)waited.TotalMilliseconds); }
            catch (Exception) { /* Diagnostics are best effort; Dispose must still not throw. */ }
        }
    }
}
