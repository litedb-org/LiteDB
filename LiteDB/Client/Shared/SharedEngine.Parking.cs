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
        // The fingerprinted values of _settings at construction. A connection whose settings changed in place
        // since (Rebuild to another password or collation) no longer matches the fingerprint its lease took at
        // open, so an opener with the old settings must never adopt it (review r-linger-s6 F1).
        private EngineSettingsFingerprint _constructedValues;
        // How long a refused park of the current release waited for the tenure it ended.
        private TimeSpan _parkWaited;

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
            catch (Exception cleanup) when (pinError != null) { pinError.Attach(SecondaryFailure.SharedRelease, cleanup); }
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
                if (_constructedValues == null || !_constructedValues.Equals(_settings.ConnectionValues())) return Refused("settings-changed");
                // Another database tries again to rebuild the indexes, for example after the colliding one was dropped.
                if (_settings.ComputedIndexRebuildPostponed) return Refused("rebuild-postponed");
                // The close repeats the damaged reads and marks the file, which needs this connection's participant.
                if (this.HasDamagedReads) return Refused("damaged-reads");
                if (!(_readers is SharedMemoryReaders mapped) || mapped.Table == null) return Refused("no-participant");
                SharedMutexPin pin;
                using (UninterruptedLock.Enter(_useLock))
                {
                    if (!this.ParkableLocked()) return Refused("busy");
                    pin = _pin;
                }
                if (pin != null)
                {
                    // Rule 6: the tenure ends now, as at its idle limit: main, WRITE and the core end with it.
                    // Dispose's one bound covers this wait too, when the park is refused (AwaitPinsReleased).
                    var waited = Stopwatch.StartNew();
                    using var waiting = pin.BeginRelease(force: false);
                    try
                    {
                        if (!pin.CanWaitFrom(Thread.CurrentThread) || !pin.WaitEnded(DisposeCallWait)) return Refused("tenure");
                    }
                    finally { _parkWaited = waited.Elapsed; }
                    try { pin.WaitReleased(); }
                    catch (Exception error) { pinError = error; return Refused("tenure-close-failed"); }
                }
                // A tenure that ended on its own and is still releasing its participant reference: not
                // waited for here (Dispose waits for it, within its bound); the connection is not parked.
                if (!this.EndingPinsReleased()) return Refused("tenure");
                using (UninterruptedLock.Enter(_useLock))
                {
                    if (!this.ParkableLocked() || _pin != null || _engine != null || _mappedWriterHeld || _databaseUsers != 0 ||
                        _owner.IsHeld || _acquiring.Count != 0) return Refused("busy");
                    _parked = parking = true;
                }
                if (mapped.TryPark(this, fingerprint)) return true;
            }
            catch (Exception)
            {
                // Parking is an optimisation: any failure closes the connection as before.
            }
            if (parking) using (UninterruptedLock.Enter(_useLock)) _parked = false;
#endif
            return false;
        }

#if NET8_0_OR_GREATER
        // Caller holds _useLock. Rules 3 to 7 of design 6.2.
        private bool ParkableLocked()
        {
            if (Volatile.Read(ref _disposed) != 0 || _parked || _disposeAfterCall != null || Volatile.Read(ref _deferredPin) != null) return false;
            if (_admittedCalls != 0 || _retainedReads.Count != 0 || _releaseNativeAfterPin) return false;
            if (_transactionRunning || _transactionUse != null || _localTransaction != null || _transactionLease != null) return false;
            // Rule 4 on the phase 4 line: an open handle keeps the connection from parking. A handle abandoned with its
            // tenure still bound to the pin (its release failed after it left the connection) is refused by the tenure
            // step of TryPark, which cannot end that pin (SharedLingerHandles_Tests).
            if (_handleLease != null || _mutexSnapshots.Count != 0) return false;
            using (UninterruptedLock.Enter(_localReaders)) if (_localReaders.Count != 0) return false;
            if (_engine?.StorageUncertain == true) return false;
            try { _admission?.EnsureValid(); }
            catch (Exception) { return false; }
            return true;
        }

        // Every pin of this connection that started closing has released (the list stays for Dispose).
        private bool EndingPinsReleased()
        {
            List<SharedMutexPin> pins;
            using (UninterruptedLock.Enter(_useLock)) pins = new List<SharedMutexPin>(_endingPins);
            foreach (var pin in pins)
                if (pin.IsHolder(Thread.CurrentThread) || !pin.WaitEnded(TimeSpan.Zero)) return false;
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
            // A transaction the previous database lost on some thread is not the adopter's to report (r-linger-s6 F2).
            using (UninterruptedLock.Enter(_transactionEnd)) _lost = null;
            // Results and handles of the previous database keep its record of failed calls (#2803).
            _callFailure = new SharedCallFailure();
            this.ResetConnectionCounters();
            using (UninterruptedLock.Enter(_useLock)) _parked = false;
        }

        /// <summary>Connection reuse: the parked connection an opener with these settings adopts, or null.</summary>
        internal static SharedEngine TryAdopt(EngineSettings settings, EngineSettingsFingerprint fingerprint) =>
            SharedParticipantRegistry.TryAdopt(settings, fingerprint);
#else
        internal static SharedEngine TryAdopt(EngineSettings settings, EngineSettingsFingerprint fingerprint) => null;
#endif

        /// <summary>
        /// Q2 (owner decision 2026-12-17): this connection opted out of durable commits, so it may
        /// park next to WAL content its tenure synced (the idle stamp then covers the WAL), and its
        /// idle checkpoint is deferred to the participant's drain while the WAL is small.
        /// </summary>
        internal bool LingersWithSyncedLog => !_settings.DurableCommits && !_settings.ReadOnly;

#if DEBUG || TESTING
        internal bool Parked => _parked;
        internal bool Disposed => Volatile.Read(ref _disposed) != 0;
#endif

        // Why a park was refused is not observable: the connection then closes exactly as Dispose would.
        private static bool Refused(string reason) => false;
    }
}
