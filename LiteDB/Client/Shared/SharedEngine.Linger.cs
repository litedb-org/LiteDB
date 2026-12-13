using System;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB
{
    public partial class SharedEngine
    {
        // Caller owns main. Protected snapshots never bypass ordinary admission.
        private LiteEngine TakeLingerSnapshot(bool abandoned)
        {
#if NET8_0_OR_GREATER
            if (this.CanScope && _settings.SharedOneFile && _settings.SharedLinger > 0)
                return (_readers as SharedMemoryReaders)?.Table.ProtectedSnapshot.Take(abandoned);
#endif
            return null;
        }

        private LiteEngine ParkLingerSnapshot(LiteEngine snapshot)
        {
#if NET8_0_OR_GREATER
            if (this.CanScope && _settings.SharedOneFile && _settings.SharedLinger > 0 && snapshot.CanRetainSharedSnapshot)
            {
                (_readers as SharedMemoryReaders).Table.ProtectedSnapshot.Park(snapshot);
                return null;
            }
#endif
            return snapshot;
        }

        /// <summary>
        /// The idle checkpoint (linger design v2.1 section 3.2): the last connection of a process
        /// that committed completes the data file before its participant may go idle. Runs on
        /// the disposing thread before the connection is marked disposed, only inside the writer
        /// tenure this connection already holds and can enter without waiting. Anything else
        /// means "not attempted": Dispose continues as without linger, and that close
        /// checkpoints when the process is alone. Never throws, never takes ownership.
        /// </summary>
        private void IdleCheckpoint()
        {
#if NET8_0_OR_GREATER
            // Shared linger off: nothing of this step exists.
            if (_settings.SharedLinger <= 0) return;
            var table = (_readers as SharedMemoryReaders)?.Table;
            if (table == null) return;
            // The close that follows reports this decision if it leaves WAL content.
            table.IdleDecision = null;
            try
            {
                // The participant's last connection, no result open, and this process committed.
                if (!table.IdleCheckpointDue) { IdleStage("skip:not-due"); return; }
                // WAL truncation's one definition of empty: an emptied encrypted log keeps its preamble.
                if (_settings.SharedLogIsEmpty()) { IdleStage("skip:log-empty"); return; }
                // Not from inside one of this connection's own calls or callbacks.
                if (this.AdmittedDepth() != 0)
                {
                    table.IdleDecision = SharedIdleSkip.Reentrant;
                    IdleStage("skip:reentrant");
                    return;
                }
                // Another attached process in use that may write is the later writable leaver: the
                // duty is its own, and work done here would be repeated. Peers that are all idle (or
                // draining), or in use with read-only access only, do not prevent the step (S3b):
                // this is the last writable leaver. The checkpoint backfills and syncs everything no
                // reader lease of any process still needs, and empties the WAL where truncation is
                // allowed. Idle peers leave at their next tick because this commit moved the content
                // words; whoever detaches last empties the WAL (design 3.5).
                if (table.HasPeerInUse())
                {
                    Reachability.Sometimes("refusal:linger-idle-checkpoint-peer");
                    table.IdleDecision = SharedIdleSkip.PeerAttached;
                    IdleStage("skip:peer");
                    return;
                }
                IdleStage("due");
                var pin = _pin;
                if (pin == null || !pin.TryEnterIdle())
                {
                    Reachability.Sometimes("refusal:linger-idle-checkpoint-no-tenure");
                    table.IdleDecision = SharedMemoryReaderTable.IdleNoTenure;
                    IdleStage("skip:no-tenure");
                    return;
                }
                try
                {
                    IdleStage("entered");
                    // CHECKPOINT = 0 disables close checkpoints, here too.
                    if (_engine.Pragma(Pragmas.CHECKPOINT).AsInt32 <= 0)
                    {
                        Reachability.Sometimes("refusal:linger-idle-checkpoint-disabled");
                        IdleStage("skip:disabled");
                        return;
                    }
                    table.ValidateWriter();
                    _engine.Checkpoint();
                    Reachability.Sometimes("maintenance:linger-idle-checkpoint");
                    IdleStage("checkpointed");
                }
                // A stopped core leaves through its forced release, which this waits for.
                finally { this.CloseDatabase(pin); }
            }
            catch (Exception error)
            {
                // Not clean: the participant will not linger and the WAL stays authoritative.
                Reachability.Sometimes("refusal:linger-idle-checkpoint-failed");
                table.IdleDecision = SharedMemoryReaderTable.IdleFailed;
                SharedDiagnostics.Failed(_settings.Filename, error);
                IdleStage("failed");
            }
#endif
        }

#if NET8_0_OR_GREATER
#if DEBUG || TESTING
        /// <summary>Test injector: "skip:reason"; "due" once a checkpoint is due and before the tenure is
        /// entered; "entered" and "checkpointed" inside it; "failed" after a caught failure.</summary>
        internal static Action<string> IdleCheckpointStage;
#endif
        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        private static void IdleStage(string stage)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint("IdleCheckpointStage");
            IdleCheckpointStage?.Invoke(stage);
#endif
        }
#endif
    }
}
