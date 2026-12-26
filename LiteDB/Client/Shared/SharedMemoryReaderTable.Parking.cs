#if NET8_0_OR_GREATER
using System;
using System.Threading;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    // Connection reuse (Shared linger S6, design v2.3 sections 5.1, 6.2, 6.3): one slot per participant.
    // A parked connection holds no participant reference: the reference its facade owned becomes the
    // participant's idle reference, so _references == 0 still means nothing uses the participant.
    internal sealed partial class SharedMemoryReaderTable
    {
        // Set only while idle: the connection parked when this participant became idle, the settings it
        // was constructed from, and its detached facade.
        private SharedEngine _parked;
        private EngineSettingsFingerprint _parkedFingerprint;
        private SharedMemoryReaders _parkedFacade;
        // Taken out of the slot at T3; the close disposes it before it releases anything.
        private SharedEngine _evicted;

        internal bool TryRetain()
        {
            var retained = this.TryRetain(out var evicted);
            DisposeEvicted(evicted);
            return retained;
        }

        /// <summary>
        /// Take a reference. An idle participant is reused (T2): its idle reference goes to the opener,
        /// and a connection parked in it is handed back in <paramref name="evicted"/>, for the caller to
        /// dispose outside every gate (an opener that did not adopt it has other settings, design 6.3).
        /// </summary>
        internal bool TryRetain(out SharedEngine evicted)
        {
            evicted = null;
            using (UninterruptedLock.Enter(_gate))
            {
                while (_closing)
                {
                    if (_closeThread == Thread.CurrentThread)
                        throw new InvalidOperationException("Recursive Shared participant open during release is unsupported.");
                    UninterruptedLock.WaitOn(_gate);
                }
                if (_references == 0) return false;
                if (_idle)
                {
                    this.LeaveIdleLocked();
                    evicted = this.TakeParkedLocked();
                    // Transfer the idle reference to the new facade.
                    return true;
                }
                _references++;
                return true;
            }
        }

        internal void Release() => this.Release(stampRefused: false);

        // stampRefused: a refused park already captured the stamp for this last release, and it refused.
        private void Release(bool stampRefused)
        {
            // Only a clean participant lingers. The stamp reads files, so take it
            // before the gate; a racing retain or writer voids it below.
            var stamp = !stampRefused && Settings.SharedLingerMilliseconds > 0 && ClosedCallback != null && Volatile.Read(ref _references) == 1
                ? SharedIdleStamp.TryCapture(this) : null;
            using (UninterruptedLock.Enter(_gate))
            {
                if (--_references != 0) return;
                if (!this.TryEnterIdle(stamp))
                {
                    _closing = true;
                    _closeFromIdle = false;
                    stamp = null;
                }
            }
            // Idle now: at most SharedIdleTicker.Cap idle participants per process (design 5.4).
            if (stamp != null) SharedIdleTicker.EnforceCap();
            else CloseResources(drain: null, stamp: null);
        }

        // T2, caller holds the gate: the opener leaves the gate with the marker cleared and no tick watching.
        // Bind first: a refusal (another process coordinates through another -shm) leaves it idle.
        private void LeaveIdleLocked()
        {
            Authority.Rebind(Admission.Identity);
            this.HoldFiles(true);
            _idle = false;
            _stamp = null;
            SharedIdleTicker.Unregister(this);
            this.PublishIdleUntil(0);
            Interlocked.Exchange(ref ReadCache.LingerDeadline, 0);
        }

        /// <summary>
        /// Idle, the retained snapshots keep their open files but not .NET's lock on them (Unix, <see
        /// cref="LiteEngine.HoldReadLocks"/>): the files may be replaced, and the stamp notices it. Taken back before
        /// the stamp is compared, so nothing can be replaced between that and the reuse. Nobody else uses the
        /// snapshots here: the participant is idle, its cache timer at most closes one.
        /// </summary>
        private void HoldFiles(bool hold)
        {
            try
            {
                ReadCache.Snapshot?.Engine.HoldReadLocks(hold);
                ProtectedSnapshot.HoldReadLocks(hold);
            }
            catch (Exception) { /* A snapshot without its lock back is not used (ReadLocksReleased). */ }
        }

        // Caller holds the gate.
        private SharedEngine TakeParkedLocked()
        {
            var parked = _parked;
            _parked = null;
            _parkedFingerprint = null;
            _parkedFacade = null;
            return parked;
        }

        // Caller holds the gate: the disposing facade is the participant's only reference, nothing else is open.
        private bool ParkableLocked() =>
            _references == 1 && _facades == 1 && _versions.Count == 0 && !_idle && !_closing && _maintenanceDepth == 0 && _parked == null;

        /// <summary>
        /// T1 with an offered connection (design 5.2, 6.2 rule 8): the disposing connection's facade holds
        /// the participant's last reference and the connection has no tenure, core or open result. When a
        /// stamp is valid the participant becomes idle with the connection parked in its slot, and the
        /// facade's reference becomes the idle one. False changes nothing: the connection then closes as
        /// it would have, and its facade's release decides idle or close as before.
        /// </summary>
        internal bool TryPark(SharedMemoryReaders facade, SharedEngine connection, EngineSettingsFingerprint fingerprint)
        {
            if (fingerprint == null || Settings.SharedLingerMilliseconds <= 0 || ClosedCallback == null) return false;
            using (UninterruptedLock.Enter(_gate)) if (!this.ParkableLocked()) return Refused("participant-in-use");
            // Q2: a writable connection that opted out of durable commits, of a participant that made such
            // commits, may park next to the synced WAL content they left.
            var stamp = SharedIdleStamp.TryCapture(this, allowLog: connection.LingersWithSyncedLog && this.CommittedOptedOut);
            if (stamp == null)
            {
                // The release that follows would capture the same refusal: one capture per last leave.
                facade.RefuseStamp();
                return Refused("not-clean");
            }
            ParkStage("stamped");
            using (UninterruptedLock.Enter(_gate))
            {
                if (!this.ParkableLocked()) return Refused("participant-in-use");
                if (!this.TryEnterIdle(stamp)) { facade.RefuseStamp(); return Refused("not-clean"); }
                this.RemoveFacadeLocked(facade);
                facade.SurrenderLocked(this);
                _parked = connection;
                _parkedFingerprint = fingerprint;
                _parkedFacade = facade;
            }
            // Parked: nothing after this point may undo it.
            try
            {
                Reachability.Sometimes("situation:linger-connection-parked");
                ParkStage("parked");
                SharedIdleTicker.EnforceCap();
            }
            catch (Exception) { /* The cap is enforced again at the next idle entry. */ }
            return true;
        }

        /// <summary>An opener's settings equal those of the connection parked here (no validation yet).</summary>
        internal bool ParkedMatches(EngineSettingsFingerprint fingerprint)
        {
            using (UninterruptedLock.Enter(_gate)) return _idle && _parked != null && _parkedFingerprint.Equals(fingerprint);
        }

        /// <summary>
        /// T2 for an opener whose settings equal the parked connection's (design 6.3). The caller already
        /// validated the files (4.2). The idle reference goes back to the parked connection's facade.
        /// Null when the participant is no longer idle (a drain began: the opener goes cold) or the
        /// slot holds no matching connection.
        /// </summary>
        internal SharedEngine TryAdoptParked(EngineSettingsFingerprint fingerprint, EngineSettings requested)
        {
            SharedEngine adopted;
            SharedMemoryReaders facade;
            using (UninterruptedLock.Enter(_gate))
            {
                while (_closing)
                {
                    if (_closeThread == Thread.CurrentThread) return null;
                    UninterruptedLock.WaitOn(_gate);
                }
                if (!_idle || _parked == null || !_parkedFingerprint.Equals(fingerprint)) return null;
                facade = _parkedFacade;
                this.LeaveIdleLocked();
                adopted = this.TakeParkedLocked();
                _facades++;
                if (facade.Writable) _writableFacades++;
                facade.ReattachLocked();
            }
            // As AttachFacade: a writable connection that attaches may write, so this process is no longer leaving.
            if (facade.Writable) this.WithdrawLeaving();
            this.NoteAccess(requested);
            Reachability.Sometimes("situation:linger-connection-adopted");
            return adopted;
        }

        /// <summary>A parked connection that left its slot without being adopted: dispose it for real, with no gate held.</summary>
        internal static void DisposeEvicted(SharedEngine evicted)
        {
            if (evicted == null) return;
            Reachability.Sometimes("situation:linger-connection-evicted");
            try { evicted.Dispose(); }
            catch (Exception) { /* It holds no tenure, core or result; nothing of it can fail a close or an open. */ }
        }

#if DEBUG || TESTING
        internal SharedEngine ParkedConnection { get { using (UninterruptedLock.Enter(_gate)) return _parked; } }
        /// <summary>Tests: "refused:reason", "stamped", "parked".</summary>
        internal static Action<string> ParkingStage;
#endif
        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        private static void ParkStage(string stage)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint("ParkingStage");
            ParkingStage?.Invoke(stage);
#endif
        }

        private static bool Refused(string reason)
        {
            ParkStage("refused:" + reason);
            return false;
        }
    }
}
#endif
