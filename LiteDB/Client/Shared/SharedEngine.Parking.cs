using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB
{
    /// <summary>
    /// Shared linger connection reuse (S6, design v2.3 sections 6.2 and 6.3). The release of a lease with
    /// no call in flight may park the connection in its idle participant instead of disposing it. A parked
    /// connection holds no tenure, core, result or participant reference: only its settings, mutex handles,
    /// native admission and (on Windows) its idle file-handle cache. A later opener with equal settings
    /// adopts it; anything else that ends the idle state disposes it.
    /// </summary>
    public partial class SharedEngine
    {
        // Parked in its idle participant: every admission is refused until an opener adopts it.
        private volatile bool _parked;

        /// <summary>
        /// The release of a lease that found no call in flight. Runs the idle step once, then parks the
        /// connection or, when it cannot, disposes it exactly as <see cref="Dispose()"/> would. Returns true
        /// when parked.
        /// </summary>
        internal bool ReleaseFromLease(EngineSettingsFingerprint fingerprint)
        {
            if (Volatile.Read(ref _disposed) != 0) { this.AwaitDisposeCompletion(); return false; }
            // A release from inside the connection's own core teardown throws as Dispose does; never parks.
            this.ThrowIfTeardownReentry();
            this.IdleCheckpoint();
            Exception pinError = null;
            if (fingerprint != null && this.TryPark(fingerprint, out pinError)) return true;
            try { this.DisposeAfterIdleStep(); }
            finally { GC.SuppressFinalize(this); }
            // The close error of a tenure this release ended, as Dispose reports the one it ends.
            if (pinError != null) ExceptionDispatchInfo.Capture(pinError).Throw();
            return false;
        }

        private bool TryPark(EngineSettingsFingerprint fingerprint, out Exception pinError)
        {
            pinError = null;
#if NET8_0_OR_GREATER
            var parking = false;
            try
            {
                // 6.2 rules 1 and 2: one-file mapped Shared with linger on, no caller stream or callback.
                if (_settings.SharedLinger <= 0 || !_settings.SharedOneFile || !this.CanScope) return Refused("settings");
                if (!(_readers is SharedMemoryReaders mapped) || mapped.Table == null) return Refused("no-participant");
                SharedMutexPin pin;
                lock (_useLock)
                {
                    if (!this.ParkableLocked()) return Refused("busy");
                    pin = _pin;
                }
                if (pin != null)
                {
                    // Rule 6: the tenure ends now, as at its idle limit: main, WRITE and the core end with it.
                    pin.RequestRelease(force: false);
                    if (!pin.CanWaitFrom(Thread.CurrentThread) || !pin.WaitEnded(DisposeCallWait)) return Refused("tenure");
                    try { pin.WaitReleased(); }
                    catch (Exception error) { pinError = error; return Refused("tenure-close-failed"); }
                }
                // A tenure that ended on its own may still be releasing its participant reference.
                if (!this.EndingPinsReleased()) return Refused("tenure");
                lock (_useLock)
                {
                    if (!this.ParkableLocked() || _pin != null || _engine != null || _mappedWriterHeld || _databaseUsers != 0 ||
                        _owner.IsHeld || _acquiring.Count != 0) return Refused("busy");
                    _parked = parking = true;
                }
                ParkStage("offered");
                if (mapped.TryPark(this, fingerprint)) return true;
            }
            catch (Exception)
            {
                // Parking is an optimisation: any failure closes the connection as before.
            }
            if (parking) lock (_useLock) _parked = false;
#endif
            return false;
        }

#if NET8_0_OR_GREATER
        // Caller holds _useLock. Rules 3 to 7 of design 6.2.
        private bool ParkableLocked()
        {
            if (Volatile.Read(ref _disposed) != 0 || _parked || _disposeAfterCall != null || Volatile.Read(ref _deferredPin) != null) return false;
            if (_admittedCalls != 0 || _retainedReads != 0 || _releaseNativeAfterPin) return false;
            if (_transactionRunning || _transactionUse != null || _localTransaction != null || _transactionLease != null) return false;
            // Phase 4 handles: S7 owns their interplay with parking; a connection with a handle is never parked.
            if (_handleLease != null || _mutexSnapshots.Count != 0) return false;
            lock (_localReaders) if (_localReaders.Count != 0) return false;
            if (_engine?.StorageUncertain == true) return false;
            try { _admission?.EnsureValid(); }
            catch (Exception) { return false; }
            return true;
        }

        // Wait, bounded, for pins of this connection that started closing; the list stays for Dispose.
        private bool EndingPinsReleased()
        {
            List<SharedMutexPin> pins;
            lock (_useLock) pins = new List<SharedMutexPin>(_endingPins);
            var waited = Stopwatch.StartNew();
            foreach (var pin in pins)
            {
                if (pin.IsHolder(Thread.CurrentThread)) return false;
                var remaining = DisposeCallWait - waited.Elapsed;
                if (!pin.WaitEnded(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero)) return false;
            }
            return true;
        }

        /// <summary>
        /// An opener whose settings equal this connection's adopted it (the participant left the idle state
        /// with its reference on this connection's facade). Per-connection diagnostics start afresh.
        /// </summary>
        internal void Adopted()
        {
            // The WAL recovery a previous LiteDatabase saw is not the new one's ($database reports it).
            _recoveryReport = null;
            lock (_useLock) _parked = false;
            ParkStage("adopted");
        }

        /// <summary>Connection reuse: the parked connection an opener with these settings adopts, or null.</summary>
        internal static SharedEngine TryAdopt(EngineSettings settings, EngineSettingsFingerprint fingerprint) =>
            SharedParticipantRegistry.TryAdopt(settings, fingerprint);
#else
        internal static SharedEngine TryAdopt(EngineSettings settings, EngineSettingsFingerprint fingerprint) => null;
#endif

#if DEBUG || TESTING
        internal bool Parked => _parked;
        internal bool Disposed => Volatile.Read(ref _disposed) != 0;
        /// <summary>Tests: "refused:reason", "offered" (the connection is quiescent and offered to its participant), "adopted".</summary>
        internal static Action<string, SharedEngine> ParkingStage;
#endif

        [Conditional("DEBUG"), Conditional("TESTING")]
        private void ParkStage(string stage)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint("SharedEngineParkingStage");
            ParkingStage?.Invoke(stage, this);
#endif
        }

        private bool Refused(string reason)
        {
            this.ParkStage("refused:" + reason);
            return false;
        }
    }
}
