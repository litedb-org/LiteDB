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
                if (!LogHasContent(_settings.Filename)) { IdleStage("skip:log-empty"); return; }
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

        // With Shared linger on: the tenure of this connection that closed last, which may still be
        // releasing its participant reference on its holder thread.
        private volatile SharedMutexPin _endedTenure;

        /// <summary>Runs on the holder thread when a pin starts to close.</summary>
        private void NoteEndedTenure(SharedMutexPin pin)
        {
#if NET8_0_OR_GREATER
            if (_settings.SharedLinger > 0) _endedTenure = pin;
#endif
        }

        /// <summary>
        /// A tenure that ended on its own (another connection or process asked for the writer)
        /// releases the main mutex first and its participant reference afterwards, on its holder
        /// thread. If that reference is the participant's last, the final close runs there, after
        /// this Dispose has returned, and the data file is complete only a moment later.
        /// Dispose therefore waits for it, as it waits for a tenure it ends itself. A Dispose
        /// called from inside one of the connection's own calls does not wait: it is deferred,
        /// and the call that carries it waits here when it completes the Dispose.
        /// </summary>
        /// <remarks>
        /// Bounded like Dispose's wait for calls of other threads (<see cref="DisposeCallWait"/>).
        /// At the bound Dispose neither waits on nor throws: it reports
        /// <see cref="SharedIdleSkip.TenureReleaseTimeout"/> and goes on. The holder thread then
        /// still holds its participant reference, so this Dispose does not close the
        /// participant: the final close runs on that thread when it gets there, and reports as
        /// any close does. Until then the WAL is authoritative and any open recovers it.
        /// </remarks>
        private void AwaitEndedTenure()
        {
#if NET8_0_OR_GREATER
            var ended = _endedTenure;
            if (ended == null || ended.WaitEnded(EndedTenureWait)) return;
            Reachability.Sometimes("refusal:linger-tenure-release-timeout");
            SharedDiagnostics.Skipped(_settings.Filename, SharedIdleSkip.TenureReleaseTimeout);
#endif
        }

#if DEBUG || TESTING
        internal static TimeSpan? EndedTenureWaitOverride; // tests shorten the bound
        internal static TimeSpan EndedTenureWait => EndedTenureWaitOverride ?? DisposeCallWait;
#else
        private static TimeSpan EndedTenureWait => DisposeCallWait;
#endif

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
