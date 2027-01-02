using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB
{
    public partial class SharedEngine
    {
        private const int BUFFERED_RESULT_VALUES = 100;
        private const int BUFFERED_RESULT_BYTES = 64 * 1024;

        private const int LEASES_UNKNOWN = 0;
        private const int LEASES_AVAILABLE = 1;
        private const int LEASES_UNAVAILABLE = 2;

        // Whether the last reader-lease registration succeeded. A pure read's ownership
        // ends before Query returns only when a larger result can be leased, so only then
        // is it scoped; without leases it streams under the mutex, beyond the call.
        private volatile int _leaseState = LEASES_UNKNOWN;

        /// <summary>
        /// Open a streaming snapshot. A result that fits the buffer budget completes
        /// under the mutex instead, without a second engine or a lease. Ordinary readers retain a process-lifetime
        /// lease and release the writer mutex before returning to the caller.
        /// </summary>
        public IBsonDataReader Query(string collection, Query query) => this.Call(() => this.QueryCore(collection, query));

        private IBsonDataReader QueryCore(string collection, Query query)
        {
            var reads = query?.ForUpdate != true && query?.Into == null;
#if NET8_0_OR_GREATER
            if (reads && this.CanScope)
            {
                // Refuse before taking the cache gate: its expiry worker may be
                // closing native admission retained by the outer rebuild callback.
                this.ThrowIfCallerRetainsOwnership();
                var coordinated = this.TryQueryCoordinated(collection, query);
                if (coordinated != null) return coordinated;
            }
#endif
            if (reads && this.UsesMappedTenure && !_transactionRunning)
            {
                var retained = this.TryQueryRetained(collection, query);
                if (retained != null) return retained;
            }
            SharedMutexPin use;
            if (reads && _pin == null)
            {
                // The same acquisition as OpenDatabase. Where it would open the writable
                // operation engine, a pure read opens the read-only snapshot engine instead.
                var recoveredAbandonedOwner = this.EnterOwner(scoped: this.CanScope && _leaseState == LEASES_AVAILABLE);
                try { RejectAbandonedTransaction(); }
                catch (Exception error) { this.GiveBack(false, error); throw; }
                // As in OpenDatabase, an open engine is checked and counted under one lock,
                // so a reader disposed on another thread cannot close it in between. Only
                // this owner opens an engine, so a null engine stays null until it does.
                bool needsEngine;
                using (UninterruptedLock.Enter(_useLock))
                {
                    try { this.AdmitLocked(); }
                    catch (Exception error) { this.GiveBack(false, error); throw; }
                    needsEngine = !_transactionRunning && _engine == null;
#if DEBUG || TESTING
                    if (!needsEngine) this.BeforeCountingUser?.Invoke();
#endif
                    if (!needsEngine) _databaseUsers++;
                }
                if (needsEngine)
                {
                    var readOnly = this.TakeLingerSnapshot(recoveredAbandonedOwner) ?? this.TryOpenSnapshot(recoveredAbandonedOwner);
                    if (readOnly != null) return this.QuerySnapshot(collection, query, readOnly);
                    var admitted = false;
                    // The file needs a writable open first (creation, upgrade, index
                    // migration, format promotion, auto-rebuild): proceed as before.
                    using (UninterruptedLock.Enter(_useLock))
                    {
                        ExceptionDispatchInfo refusal = null; // thrown after the catch block, see NestingGuard
                        try
                        {
                            this.EnterMappedWriter();
                            this.OpenEngine(recoveredAbandonedOwner, writing: true);
                            admitted = true;
                        }
                        catch (Exception ex) when (WriteFailure.IsNotPermitted(ex) && !WriteFailure.IsSync(ex) && !_settings.ReadOnly && !_settings.ComputedIndexRebuildPostponed)
                        {
                            // Without write access the computed indexes cannot be rebuilt, but reading works.
                            _settings.ComputedIndexRebuildPostponed = true;
                            readOnly = this.TryOpenSnapshot(recoveredAbandonedOwner);
                            if (readOnly == null)
                            {
                                _settings.ComputedIndexRebuildPostponed = false;
                                refusal = ExceptionDispatchInfo.Capture(ex);
                                this.GiveBack(true, ex);
                            }
                            else
                            {
                                this.ExitMappedWriter(false);
                                this.EndWriterPressure();
                                LiteDB.Engine.LiteEngine.WarnComputedRebuildPostponed(ex);
                            }
                        }
                        catch (Exception error)
                        {
                            refusal = ExceptionDispatchInfo.Capture(error);
                            this.GiveBack(true, error);
                        }
                        refusal?.Throw();
                        if (admitted) _databaseUsers++;
                    }
                    if (!admitted) return this.QuerySnapshot(collection, query, readOnly);
                }
                use = null;
            }
            else use = this.OpenDatabase(writing: !reads);

            // Write queries and explicit transactions retain their writer ownership.
            if (_transactionRunning || !reads)
            {
                return this.QueryUnderMutex(collection, query, use);
            }

            LiteEngine snapshot = null;
            IDisposable lease = null;
            var closeDatabase = true;
            Exception failure = null;
            BufferedDataReader partial = null;
            try
            {
                // No snapshot shows what the running write operation of this thread has stored. The whole result
                // is read at once: an open reader would keep the ownership beyond that operation.
                if (query.ReadOwnWrites && _engine.HasThreadTransaction) return this.ReadWhole(collection, query);

                // A direct owner must establish protection before executing the query: a
                // reader cannot escape its thread if registration subsequently fails.
                if (_owner.OwnsDirectly || _settings.SharedOneFile)
                {
                    lease = this.TryRegisterLease();
                    if (lease == null)
                    {
                        closeDatabase = false;
                        this.CloseDatabase(use);
                        return this.QueryCore(collection, query);
                    }
                }

                // A user callback can be stateful. Speculative buffering followed
                // by snapshot replay would execute it twice for the discarded
                // prefix, so transformed queries always take the one-pass path.
                if (_settings.ReadTransform == null)
                {
                    var buffered = this.TryBufferResult(collection, query);
                    if (buffered != null)
                    {
                        partial = buffered;
                        try { this.ProbeLeases(_engine.ReadVersion); }
                        catch (Exception error) when (buffered.TakeEnd(error)) { }
                        return buffered;
                    }
                }

                // Replay and registration are ordered with commits/checkpoints by
                // the mutex. This engine's index never changes for the query lifetime.
                lease = lease ?? this.TryRegisterLease();
                if (lease == null)
                {
                    // No lease can protect a snapshot (for example, a read-only
                    // directory). Stream under the mutex, as before v13.
                    closeDatabase = false;
                    return this.QueryUnderMutex(collection, query, use);
                }
                var settings = _settings.Clone();
                // The snapshot is read-only, but the connection's own answer to a legacy file stands.
                settings.LegacyIndexScan = _settings.LegacyIndexScan;
                settings.ReadOnly = true;
                settings.Upgrade = false;
                settings.AutoRebuild = false;
                settings.SharedReadSnapshot = true;
                settings.CoordinationSignals = null;
                this.NoteCheckpointPragma(snapshot = new LiteEngine(settings));
                var reader = this.ReadSnapshot(snapshot, collection, query);
                var ownedSnapshot = snapshot;
                var ownedLease = lease;
                var owner = this.AddLocalReader();
                var result = new SharedDataReader(reader, () =>
                {
                    var ends = new CleanupSteps();
                    ends.Run(ownedSnapshot.Dispose);
                    ends.Run(ownedLease.Dispose);
                    ends.Run(() => this.RemoveLocalReader(owner, ownedSnapshot));
                    ends.ThrowFirst();
                }, ownsResources: true, leaseFiles: (_readers as SharedReaderRegistry)?.LeaseFiles, calls: _callFailure);
                // The escaping result now owns disposal; a lease finalizer must
                // not unregister it before the cursor releases its pages.
                GC.SuppressFinalize(ownedLease);
                snapshot = null;
                lease = null;
                return result;
            }
            catch (Exception error) when (error.Note(out failure)) { throw; }
            finally { this.EndSnapshotRead(null, snapshot, lease, use, closeDatabase ? ReadEnd.Close : ReadEnd.Kept, failure, partial); }
        }

        /// <summary>
        /// Stream from this process' engine while retaining the mutex (or the
        /// caller's pin) until the reader is disposed. The caller has opened the database.
        /// </summary>
        private IBsonDataReader QueryUnderMutex(string collection, Query query, SharedMutexPin use)
        {
            ExceptionDispatchInfo failure; // thrown after the catch block, see NestingGuard
            try
            {
                var reader = _engine.Query(collection, query);
                use?.ToHold();
                // Any thread may dispose the reader and so end its mutex ownership.
                var generation = use == null ? _owner.Generation : -1;
                return this.RetainingReader(reader, () => this.CloseDatabase(use, hold: true, generation), use, generation);
            }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(error);
                this.EndCall(use, error);
            }

            failure.Throw();
            return null;
        }

        private IDisposable TryRegisterLease() => this.TryRegisterLease(_engine.ReadVersion);

        private IDisposable TryRegisterLease(int version)
        {
            try
            {
                var lease = _readers.Register(version);
                _leaseState = LEASES_AVAILABLE;
                return lease;
            }
            catch (Exception ex) when (!(ex is SharedGenerationCapacityException) && (ex is IOException || ex is UnauthorizedAccessException))
            {
                _leaseState = LEASES_UNAVAILABLE;
                return null;
            }
        }

        /// <summary>
        /// A connection's first pure reads may never need a lease (small results). Register
        /// and drop one once, under the mutex and at this snapshot's own version, to learn
        /// whether later reads may use a scoped ownership.
        /// </summary>
        private void ProbeLeases(int version)
        {
            if (_leaseState != LEASES_UNKNOWN) return;
            try
            {
                _readers.Probe(version);
                _leaseState = LEASES_AVAILABLE;
            }
            catch (Exception ex) when (!(ex is SharedGenerationCapacityException) && (ex is IOException || ex is UnauthorizedAccessException))
            {
                _leaseState = LEASES_UNAVAILABLE;
            }
        }

        /// <summary>
        /// A pure read while no engine of this connection is open. It runs on a read-only
        /// snapshot engine opened under the mutex, the same configuration a leased reader
        /// always used (private sort space, never writes or deletes the WAL). A result
        /// within the buffer budget completes under the mutex. A larger one registers a
        /// lease for exactly this engine's read version before the mutex is released and
        /// continues the same reader, so the query is not executed a second time.
        /// The caller owns one mutex recursion, which this method releases or hands over.
        /// </summary>
        private IBsonDataReader QuerySnapshot(string collection, Query query, LiteEngine snapshot, SharedMutexPin use = null)
        {
#if NET8_0_OR_GREATER
            var coordinated = this.TryInstallCoordinated(collection, query, snapshot, use);
            if (coordinated != null) return coordinated;
#endif
            IBsonDataReader reader = null;
            IDisposable lease = null;
            var release = true;
            Exception failure = null;
            BufferedDataReader partial = null;
            try
            {
                if (_owner.OwnsDirectly || _settings.SharedOneFile)
                {
                    lease = this.TryRegisterLease(snapshot.ReadVersion);
                    if (lease == null)
                    {
                        snapshot.Dispose();
                        snapshot = null;
                        release = false;
                        if (use != null) return this.QueryUnderMutex(collection, query, use);
                        this.ReleaseSnapshotUse(use);
                        // Nothing has executed. Retry through the holder so an unleased
                        // streaming reader can still be disposed on any thread.
                        return this.QueryCore(collection, query);
                    }
                }
                reader = this.ReadSnapshot(snapshot, collection, query);

                List<BsonValue> prefix = null;
                // A stateful user callback must not see a discarded prefix; with one the
                // snapshot streams in one pass, as before.
                if (_settings.ReadTransform == null)
                {
                    var buffered = this.TryBuffer(reader, out prefix);
                    if (buffered != null)
                    {
                        partial = buffered;
                        try
                        {
                            this.ProbeLeases(snapshot.ReadVersion);
                            // Not a snapshot taken inside a writer tenure: its next commits would pass the parked one by.
                            if (use == null) snapshot = this.ParkLingerSnapshot(snapshot);
                        }
                        catch (Exception error) when (buffered.TakeEnd(error)) { }
                        return buffered;
                    }
                }
                IBsonDataReader continued = prefix == null ? reader : new PrefixedDataReader(prefix, reader);

                lease = lease ?? this.TryRegisterLease(snapshot.ReadVersion);
                if (lease == null)
                {
                    // No lease can protect the snapshot (for example, a read-only
                    // directory). Stream under the mutex, as before v13.
                    var generation = _owner.Generation;
                    var locked = snapshot;
                    using (UninterruptedLock.Enter(_useLock)) _mutexSnapshots.Add(locked);
                    SharedOwnershipEvents.Core(this, locked, SharedOwnershipEvents.Opened);
                    snapshot = null;
                    reader = null;
                    release = false;
                    return this.RetainingReader(continued, () =>
                    {
                        var ends = new CleanupSteps();
                        ends.Run(() => this.CloseMutexSnapshot(locked));
                        ends.Run(() => _owner.Exit(generation));
                        ends.ThrowFirst();
                    }, null, generation);
                }

                var ownedSnapshot = snapshot;
                var ownedLease = lease;
                var owner = this.AddLocalReader();
                var result = new SharedDataReader(continued, () =>
                {
                    var ends = new CleanupSteps();
                    ends.Run(ownedSnapshot.Dispose);
                    ends.Run(ownedLease.Dispose);
                    ends.Run(() => this.RemoveLocalReader(owner, ownedSnapshot));
                    ends.ThrowFirst();
                }, ownsResources: true, leaseFiles: (_readers as SharedReaderRegistry)?.LeaseFiles, calls: _callFailure);
                // The escaping result now owns disposal; a lease finalizer must
                // not unregister it before the cursor releases its pages.
                GC.SuppressFinalize(ownedLease);
                snapshot = null;
                lease = null;
                reader = null;
                return result;
            }
            catch (Exception error) when (error.Note(out failure)) { throw; }
            finally { this.EndSnapshotRead(reader, snapshot, lease, use, release ? ReadEnd.ReleaseAndForget : ReadEnd.Kept, failure, partial); }
        }

        /// <summary>
        /// Open the read-only snapshot engine for a pure read, or return null when this
        /// file needs the writable operation engine first: a read-only open that fails
        /// (missing or empty file, pending upgrade, index migration or format promotion)
        /// wrote nothing, and an invalid-state header must reach AutoRebuild.
        /// </summary>
        private LiteEngine TryOpenSnapshot(bool recoveredAbandonedOwner)
        {
            // The writable engine repeats a read that failed on damage before it does anything else
            if (this.HasDamagedReads) return null;

            LiteEngine snapshot;
            try
            {
                RebuildRecovery.EnsureAvailable(_settings);
#if NET8_0_OR_GREATER
                this.EnsureReadCoordination();
#endif
                this.AtOwnershipStage("before-snapshot-open");
                snapshot = this.CreateEngine(recoveredAbandonedOwner, this.SnapshotSettings());
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                UninterruptedLock.HandBack(ex);
                return null;
            }
            if (_settings.AutoRebuild && snapshot.InvalidDatafileState)
            {
                snapshot.Dispose();
                return null;
            }
            if (snapshot.ComputedIndexesOutdated && !_settings.ReadOnly && !_settings.ComputedIndexRebuildPostponed)
            {
                // Reading works, but let the writable engine rebuild the computed indexes first.
                snapshot.Dispose();
                return null;
            }
            // A connection that only reads learns the TIMEOUT and CHECKPOINT of the database here.
            this.ObserveHandleTimeout(snapshot.HandleTimeout);
            this.NoteCheckpointPragma(snapshot);
#if DEBUG || TESTING
            this.SnapshotOpens++;
#endif
#if NET8_0_OR_GREATER
            _coordination?.Opened(snapshot.ReadVersion);
#endif
            _recoveryReport = snapshot.RecoveryReport ?? _recoveryReport;
            snapshot.RecoveryReport = _recoveryReport;
            return snapshot;
        }

        private EngineSettings SnapshotSettings()
        {
            var settings = _settings.Clone();
            // A writable connection migrates legacy index ordering on its writable open;
            // only a read-only connection may choose to scan instead.
            settings.LegacyIndexScan = _settings.ReadOnly && _settings.LegacyIndexScan;
            settings.ReadOnly = true;
            settings.Upgrade = false;
            settings.AutoRebuild = false;
            settings.SharedReadSnapshot = true;
            settings.CoordinationSignals = null;
#if NET8_0_OR_GREATER
            if (_readers is SharedMemoryReaders mapped)
            {
                // A process cache must not retain the creating facade through its
                // settings delegates, admission object or cached stream owner.
                settings.SharedReaderVersions = mapped.Table.LiveVersions;
                settings.AutoRebuildAllowed = () => false;
                settings.SharedMaintenance = null;
                settings.SharedAdmission = mapped.Table.Admission;
                settings.SharedFileHandles = null;
            }
#endif
            return settings;
        }

        /// <summary>
        /// Readers streaming under the mutex end with their ownership, like the
        /// operation engine: a later read would no longer be ordered with writers.
        /// </summary>
        private void CloseMutexSnapshotsLocked()
        {
            foreach (var snapshot in _mutexSnapshots) this.CloseRetainedCore(snapshot, checkpoint: false);
            _mutexSnapshots.Clear();
        }

        /// <summary>
        /// Close a snapshot that streamed under the mutex, unless the connection's
        /// Dispose or an exited mutex owner already closed it.
        /// </summary>
        private void CloseMutexSnapshot(LiteEngine snapshot)
        {
            using (UninterruptedLock.Enter(_useLock))
            {
                if (!_mutexSnapshots.Remove(snapshot)) return;
            }
            this.CloseRetainedCore(snapshot);
        }

        /// <summary>
        /// Read <paramref name="reader"/> to its end within the buffer budget and return the
        /// buffered result. Returns null when it exceeds the budget: <paramref name="prefix"/>
        /// then holds the buffered values and the reader is positioned on the first value
        /// that did not fit.
        /// </summary>
        private BufferedDataReader TryBuffer(IBsonDataReader reader, out List<BsonValue> prefix)
        {
            var values = new List<BsonValue>();
            var bytes = 0L;
            prefix = null;
            try
            {
                while (reader.Read())
                {
                    if (values.Count == BUFFERED_RESULT_VALUES) { prefix = values; return null; }
                    bytes += reader.Current.GetBytesCount(true);
                    if (bytes > BUFFERED_RESULT_BYTES) { prefix = values; return null; }
                    values.Add(reader.Current);
                }
            }
            catch (Exception ex) when (values.Count > 0)
            {
                // A streaming reader fails at the row that cannot be produced,
                // after yielding the rows before it. Keep that contract.
                return new BufferedDataReader(values, reader.Collection, ExceptionDispatchInfo.Capture(ex), _callFailure);
            }
            return new BufferedDataReader(values, reader.Collection, calls: _callFailure);
        }

        /// <summary>Read a result of any size to its end from the open engine.</summary>
        private IBsonDataReader ReadWhole(string collection, Query query)
        {
            var values = new List<BsonValue>();
            using (var reader = _engine.Query(collection, query))
            {
                try
                {
                    while (reader.Read()) values.Add(reader.Current);
                }
                catch (Exception ex) when (values.Count > 0)
                {
                    // As in TryBuffer: the rows before the failure come first.
                    return new BufferedDataReader(values, reader.Collection, ExceptionDispatchInfo.Capture(ex), _callFailure);
                }
                return new BufferedDataReader(values, reader.Collection, calls: _callFailure);
            }
        }
    }
}
