#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    // Lifetime references are facade/result edges, never per call or per row.
    // Equal versions share one record. All distinct versions must remain visible.
    internal sealed partial class SharedMemoryReaderTable : IWriteAdmissionSignals
    {
        private readonly object _gate = new object();
        private readonly Dictionary<int, Generation> _versions = new Dictionary<int, Generation>();
        private readonly Stack<int> _free = new Stack<int>();
        internal readonly SharedMemoryAuthority Authority;
        internal readonly SharedLocalTransactionOwner LocalTransactions = new SharedLocalTransactionOwner();
        private readonly NativeAdmission _admission;
        internal NativeAdmission Admission => _admission;
        internal readonly EngineSettings Settings;
        internal TimeSpan HandleTimeout = TimeSpan.FromSeconds(60);
        // Access is per facade (default protocol: read-only and writable facades share
        // one table), so the first facade's captured ReadOnly cannot decide the final
        // close. Once a writable facade attached, its acknowledged commits may still be
        // only in the WAL when the last facade leaves; final close completes them.
        private volatile bool _writableAttached;
        internal void NoteAccess(EngineSettings requested)
        {
            if (!requested.ReadOnly && !requested.ReadOnlyStorage) _writableAttached = true;
        }
        /// <summary>Whether final close may open a writable core and checkpoint.</summary>
        internal bool WritableFinalClose => _writableAttached || (!Settings.ReadOnly && !Settings.ReadOnlyStorage);
        internal WeakReference<Func<string, BsonValue, BsonValue>> ReadTransform;
        internal bool HasReadTransform;
        internal readonly SharedProtectedSnapshot ProtectedSnapshot;
        internal readonly SharedSnapshotCache ReadCache = new SharedSnapshotCache();
        internal readonly SharedMemoryReadAdmission Reads;
        internal Action ClosedCallback;
        private int _references = 1;
        private bool _closing;
        private int _facades, _writableFacades;
        private int _maintenanceDepth;
        internal void AttachFacade(bool writable = false)
        {
            lock (_gate)
            {
                if (_maintenanceDepth != 0) throw new InvalidOperationException("Shared maintenance requires the only participant; retry after maintenance completes.");
                _facades++;
                if (writable) _writableFacades++;
            }
#if NET8_0_OR_GREATER
            // A writable connection that attaches may write: this process is no longer leaving. A read-only
            // one never writes, so it leaves the word as it is (review r-linger-g1 F1).
            if (writable) this.WithdrawLeaving();
#endif
        }
        internal void DetachFacade(bool writable = false)
        {
            lock (_gate)
            {
                _facades--;
                if (writable) _writableFacades--;
            }
            Release();
        }
        internal IDisposable Maintain(EngineSettings settings) => new SharedMemoryMaintenance(this, settings);
        public IDisposable TryEnterTruncate() => SharedMemoryTruncate.TryEnter(Authority, Settings.Filename);
        public bool TruncateWithPeers => Settings.SharedTruncateWithPeers;
        public IDisposable TryEnterReset() => SharedMemoryTruncate.TryEnterReset(Authority, Settings.Filename);
        private readonly SharedWalReport _walReport = new SharedWalReport();
        public void WalHeld(long walBytes, long checkpointBytes, int oldestVersion) =>
            _walReport.Held(Authority, Settings.Filename, walBytes, checkpointBytes, oldestVersion);
        internal void BeginMaintenance()
        {
            lock (_gate)
            {
                if (_facades > 1 || _versions.Count != 0)
                    throw new InvalidOperationException("Shared maintenance requires the only participant. Close all other facades and readers first.");
                _maintenanceDepth++;
            }
        }
        internal bool EndMaintenance() { lock (_gate) return --_maintenanceDepth == 0; }
        private readonly SharedMemoryWriter _writer;
        // Zero references starts final close, which can still checkpoint and open
        // files. Completion observers must wait for its storage/native teardown.
        internal bool Closed { get { lock (_gate) return _references == 0 && !_closing; } }
        internal bool HasReaders { get { lock (_gate) return _versions.Count != 0; } }

        private SharedMemoryReaderTable(SharedMemoryAuthority authority, NativeAdmission admission, EngineSettings settings)
        {
            Settings = settings;
            if (settings.SharedLinger > 0) ReadCache.IdleLimit = TimeSpan.FromMilliseconds(settings.SharedLinger);
            Authority = authority;
            ProtectedSnapshot = new SharedProtectedSnapshot(authority);
            _writer = new SharedMemoryWriter(authority);
            Reads = new SharedMemoryReadAdmission(authority);
            _admission = admission;
            for (var i = authority.Header.Generations - 1; i >= 0; i--) _free.Push(i);
        }

        internal static SharedMemoryReaderTable Open(EngineSettings settings, NativeAdmission validatedAdmission = null)
        {
            var captured = settings.Clone();
            // Preserve delegate identity for admission without publishing its
            // request graph. Each facade/private cursor keeps its own transform.
            var transform = captured.ReadTransform;
            captured.ReadTransform = null;
            captured.SharedMode = true;
            // Retain only immutable opening choices, never facade callbacks/resources.
            captured.SharedReaderVersions = null;
            captured.AutoRebuildAllowed = null;
            captured.SharedMaintenance = null;
            captured.SharedAdmission = null;
            captured.SharedFileHandles = null;
            captured.CoordinationSignals = null;
            captured.DurableCommitPublication = null;
            captured.TransactionOwner = null;
            var admission = validatedAdmission?.Retain() ?? NativeAdmission.Open(captured, true);
            try
            {
                SharedOfflineUpgrade.Run(captured, admission);
                SharedMemoryReaderTable table = null;
                SharedMemoryAuthority.Open(captured, admission.Identity, current =>
                {
                    var name = SharedMutexNameFactory.Create(captured.Filename, captured.SharedMutexNameStrategy);
                    // Main and, on Unix, its lock file: a peer whose named mutex lives in another store still excludes us.
                    using var main = new SharedMainMutex(captured);
                    // A participant that claimed its slot (bootstrap released) waits at the turnstile,
                    // as every operation does: the holder sees it there for as long as it waits,
                    // whether or not its request record is still renewed, and a dead one releases it.
                    // The first opener holds bootstrap and sole DMS: nobody else is attached.
                    using var turn = current.Slot >= 0 ? SharedMutexFactory.Create(name + ".Turn") : null;
                    var held = false;
                    var abandoned = false;
                    try
                    {
                        // An attach has already spent part of the limit waiting for its request's turn.
                        var limit = current.ValidationRemaining;
                        held = turn == null ? main.TryEnter(limit, out abandoned) : main.TryEnterQueued(turn, limit, out abandoned);
                        if (!held) throw new IOException(SharedMemoryAuthority.ValidationTimedOut);
                        var coreSettings = captured.Clone();
                        coreSettings.SharedAdmission = admission;
                        table = new SharedMemoryReaderTable(current, admission, captured)
                        {
                            HasReadTransform = transform != null,
                            ReadTransform = transform == null ? null : new WeakReference<Func<string, BsonValue, BsonValue>>(transform)
                        };
                        captured.TransactionOwner = table.LocalTransactions.Token;
                        coreSettings.TransactionOwner = table.LocalTransactions.Token;
                        coreSettings.SharedReaderVersions = table.LiveVersions;
                        coreSettings.AutoRebuildAllowed = () => true;
                        coreSettings.SharedMaintenance = () => table.Maintain(coreSettings);
                        // Upgrade=true authorizes a writable v7 maintenance open
                        // before the requested read-only facade, as in Direct.
                        // Probe under main; a no-op upgrade must retain read-only
                        // storage semantics for modern databases.
                        if (coreSettings.Upgrade && LiteEngine.RequiresUpgrade(coreSettings))
                        {
                            coreSettings.ReadOnly = false;
                            coreSettings.ReadOnlyStorage = false;
                        }
                        var writable = !coreSettings.ReadOnly && !coreSettings.ReadOnlyStorage;
                        LiteEngine core = null;
                        var publish = false;
                        var validated = false;
                        if (writable) table._writer.Enter(borrowedWrite: current.Slot < 0, abandonedOwner: abandoned);
                        try
                        {
                            if (writable)
                            {
                                coreSettings.SharedWriterTenure = table.WriterTenure;
                                coreSettings.CoordinationSignals = table;
                                coreSettings.DurableCommitPublication = table.PublishDurableCommit;
                                coreSettings.OpenValidated = () => validated = true;
                                table.BeginOpenRecovery();
                            }
                            core = new LiteEngine(coreSettings);
                            captured.Collation = new Collation(core.Pragma(Pragmas.COLLATION).AsString);
                            table.HandleTimeout = core.HandleTimeout;
                            if (writable)
                            {
                                core.SyncSharedRecovery();
                                table.Opened(core.ReadVersion);
                            }
                            var errors = core.Close();
                            publish = !core.StorageUncertain && errors.Count == 0;
                        }
                        finally
                        {
                            try { core?.Close(checkpoint: false); }
                            finally
                            {
                                coreSettings.OpenValidated = null;
                                if (writable) table.ExitWriter(publish, unopened: !validated);
                            }
                        }
                    }
                    finally { if (held) main.Exit(); }
                });
                table.PublishReadOnlyAccess();
                return table;
            }
            catch { admission.Dispose(); throw; }
        }

        internal bool TryRetain()
        {
            lock (_gate)
            {
                while (_closing)
                {
                    if (_closeThread == Thread.CurrentThread)
                        throw new InvalidOperationException("Recursive Shared participant open during release is unsupported.");
                    Monitor.Wait(_gate);
                }
                if (_references == 0) return false;
                if (_idle)
                {
                    // T2: the opener leaves the gate with the marker cleared and no tick watching.
                    _idle = false;
                    _stamp = null;
                    SharedIdleTicker.Unregister(this);
                    this.PublishIdleUntil(0);
                    Interlocked.Exchange(ref ReadCache.LingerDeadline, 0);
                    // Transfer the idle reference to the new facade.
                    return true;
                }
                _references++;
                return true;
            }
        }

        internal void Release()
        {
            // Only a clean participant lingers. The stamp reads files, so take it
            // before the gate; a racing retain or writer voids it below.
            var stamp = Settings.SharedLingerMilliseconds > 0 && ClosedCallback != null && Volatile.Read(ref _references) == 1
                ? SharedIdleStamp.TryCapture(this) : null;
            lock (_gate)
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

        // An ordinary last release passes null: the full final close, as before linger.
        private void CloseResources(SharedIdleMismatch? drain, SharedIdleStamp stamp, bool sweepAllowed = true,
            Action<SharedFinalCloseResult, Exception> observe = null)
        {
            lock (_gate)
            {
                _closeThread = Thread.CurrentThread;
                // An opener that began to inspect this participant while it was idle still reads
                // its map, admission and files: release nothing before it has finished.
                while (_inspecting != 0) Monitor.Wait(_gate);
            }
            // No table gate while taking the cache gate: admission takes them in
            // the reverse order. Zero references means no facade or result remains.
            try
            {
                var close = SharedFinalCloseResult.Foreign;
                Exception failure = null;
                try
                {
                    try { ProtectedSnapshot.Dispose(); }
                    finally { ReadCache.Dispose(); }
                    // A foreign drain leaves the authority Ready with no participant,
                    // as a crash does: the next opener validates DB and WAL itself.
                    if (drain == SharedIdleMismatch.Foreign) Reachability.Sometimes("situation:linger-foreign-drain");
                    else close = SharedMemoryFinalClose.Run(this, out failure, stamp, coordinated: drain == SharedIdleMismatch.Coordinated,
                        // The sweep's cold participant keeps the linger setting, so its close is detailed too.
                        detailed: Settings.SharedLingerMilliseconds > 0);
                }
                finally
                {
                    try { Authority.Dispose(); }
                    finally
                    {
                        // Detached, native admission still held: a close that was not alone
                        // may have left WAL content to whoever detaches last (design 3.5).
                        try
                        {
                            if (observe != null) observe(close, failure);
                            else
                            {
                                string left = null;
                                var sweep = close == SharedFinalCloseResult.NotAlone && sweepAllowed
                                    ? SharedLogSweep.Run(this, out left) : SharedLogSweep.Result.None;
                                this.ReportClose(close, failure, sweep, left);
                            }
                        }
                        finally
                        {
                            // Slot, DMS and the bootstrap mutex are gone; native admission still held.
                            try { SharedMemoryFinalClose.Stage("admission-release"); }
                            finally { try { _admission.Dispose(); } finally { ClosedCallback?.Invoke(); } }
                        }
                    }
                }
            }
            finally
            {
                lock (_gate)
                {
                    // A close from idle counted against the cap until its resources were released.
                    if (_closeFromIdle) SharedIdleTicker.DrainEnded();
                    _closeThread = null;
                    _closing = false;
                    _closeFromIdle = false;
                    Monitor.PulseAll(_gate);
                }
            }
        }

        internal IDisposable Register(int version)
        {
            if (version < 0) throw new ArgumentOutOfRangeException(nameof(version));
            lock (_gate)
            {
                if (_references == 0) throw new ObjectDisposedException(nameof(SharedMemoryReaderTable));
                RequireHeader(Authority);
                if (!_versions.TryGetValue(version, out var generation))
                {
                    if (_free.Count == 0) throw new SharedGenerationCapacityException();
                    generation = new Generation { Slot = _free.Pop() };
                    _versions.Add(version, generation);
                    var packed = (long)(((ulong)(uint)~version << 32) | (uint)version);
                    Authority.Map.Store(Authority.Block + SharedMemoryLayout.ReaderOffset + generation.Slot * 8L, packed);
                }
                generation.References++;
                _references++;
                return new Registration(this, version);
            }
        }

        internal IDisposable RequestWriter(Func<bool> cancelled = null)
        {
            if (!TryRetain()) throw new ObjectDisposedException(nameof(SharedMemoryReaderTable));
            try { return new WriterRequest(this, Authority.Requests.Enter(cancelled)); }
            catch { Release(); throw; }
        }
        private sealed class WriterRequest : IDisposable
        {
            private SharedMemoryReaderTable _table;
            private readonly IDisposable _request;
            internal WriterRequest(SharedMemoryReaderTable table, IDisposable request)
            { _table = table; _request = request; }
            public void Dispose()
            {
                var table = Interlocked.Exchange(ref _table, null);
                if (table == null) return;
                try { _request.Dispose(); }
                finally { table.Release(); }
            }
        }

        internal long WriterTenure => _writer.Tenure;
        public void BindState(EngineState state, long tenure) => _writer.BindState(state, tenure);
        public void Stopped(long tenure) => _writer.Stopped(tenure);
        internal void EnterWriter(bool abandonedOwner = false) => _writer.Enter(abandonedOwner: abandonedOwner);
        internal void ValidateWriter() => RequireHeader(Authority);
        internal void ExitWriter(bool publish, bool unopened = false) => _writer.Exit(publish, unopened);
        internal void BeginOpenRecovery() => _writer.BeginOpenRecovery();
        internal void Opened(int version) => _writer.Opened(version);
        internal void Replaced(int version) => _writer.Replaced(version);
        // Every commit of a mapped core is published here (WalIndexService, DiskService).
        internal void PublishDurableCommit(int version) { _committed = true; _writer.Committed(version); }
        public void ValidateWrite() => _writer.ValidateWrite();
        public void FenceUncertain() => _writer.FenceUncertain();
        public void StructuralBegin() => _writer.StructuralBegin();
        public void StructuralEnd(int version) => _writer.StructuralEnd(version);
        public void SlotReused() => _writer.SlotReused();
        public void Committed(int version) => _writer.Committed(version);

#if DEBUG || TESTING
        [ThreadStatic] internal static Action<string> PublicationStage;
#endif
        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        internal static void PublishStage(string stage)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint("PublicationStage");
            PublicationStage?.Invoke(stage);
#endif
        }

        private void Unregister(int version)
        {
            lock (_gate)
            {
                var generation = _versions[version];
                if (--generation.References == 0)
                {
                    Authority.Map.Store(Authority.Block + SharedMemoryLayout.ReaderOffset + generation.Slot * 8L, 0);
                    _versions.Remove(version);
                    _free.Push(generation.Slot);
                }
            }
            // Release can take ReadCache.Gate on final close. Never carry the
            // reentrant table gate into it: admission takes cache -> table.
            this.Release();
        }

        public int[] FencedReaders()
        {
            lock (_gate)
            {
                // The final close checkpoints after the last reference was released (_closing):
                // it still holds bootstrap, exclusive DMS, main, WRITE and the structural fence,
                // so its fenced scan decides as any other. A closed table refuses.
                if (_references == 0 && !_closing) return null;
                return _writer.ScanFenced(Settings.SharedTruncateWithPeers);
            }
        }

        internal int[] LiveVersions()
        {
            lock (_gate)
            {
                if (_references == 0) return null;
                return _writer.Scan(Settings.SharedTruncateWithPeers);
            }
        }

        internal static void RequireHeader(SharedMemoryAuthority authority, bool initializing = false)
        {
            if ((!initializing && authority.Map.Load(SharedMemoryLayout.Control) != 1) ||
                !authority.Map.Matches(0, authority.Header.Bytes) ||
                !authority.Map.Matches(SharedMemoryLayout.Page, authority.Header.Bytes))
                throw new IOException("Shared mapped authority changed or is damaged.");
        }

        // Caller holds main ownership. Unknown liveness/records means NO checkpoint
        // or reclamation; not a synthetic minimum which could lose exact floors.
        // skipFree: a slot that is blank where it matters (block word 0 and no generation word
        // set) is free, being claimed or being released: it publishes no generation whoever
        // holds its liveness lock, so that lock is not probed. A block word of 0 next to a
        // generation word is damage, and a live slot in that state still makes the scan unknown.
        // Otherwise every slot costs one lock probe per scan, whatever the number of processes.
        internal static int[] Scan(SharedMemoryAuthority authority, bool allowWriterFence = false, bool skipFree = false)
        {
            try
            {
                RequireHeader(authority);
                // A writer may have died between any two mapped stores.  No
                // checkpoint or reclamation may treat that image as committed.
                if (!allowWriterFence && ((authority.Map.Load(SharedMemoryLayout.Control + 8) & 1) != 0 ||
                    authority.Map.Load(SharedMemoryLayout.RecoveryOwner) != 0)) return null;
                var versions = new HashSet<int>();
                for (var process = 0; process < authority.Header.Processes; process++)
                {
                    var block = SharedMemoryLayout.Blocks + (long)process * authority.Header.Stride;
                    if (skipFree && authority.Map.Load(block) == 0 &&
                        authority.Map.IsZero(block + SharedMemoryLayout.ReaderOffset, authority.Header.Generations * 8)) continue;
                    if (!authority.Locks.IsLive(process)) continue;
                    if (authority.Map.Load(block) != 1 ||
                        SharedMemoryEnvelope.IsZero(authority.Map.Read(block + 16, 16)) ||
                        !authority.Map.Read(block + 32, 16).SequenceEqual(authority.Header.Authority.ToByteArray())) return null;
                    for (var generation = 0; generation < authority.Header.Generations; generation++)
                    {
                        var packed = authority.Map.Load(block + SharedMemoryLayout.ReaderOffset + generation * 8L);
                        if (packed == 0) continue;
                        var version = unchecked((int)packed);
                        if (version < 0 || unchecked((int)(packed >> 32)) != ~version) return null;
                        versions.Add(version);
                    }
                }
                return versions.ToArray();
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ObjectDisposedException)
            { return null; }
        }

        private sealed class Generation { internal int Slot, References; }
        private sealed class Registration : IDisposable
        {
            private SharedMemoryReaderTable _table;
            private readonly int _version;
            internal Registration(SharedMemoryReaderTable table, int version) { _table = table; _version = version; }
            ~Registration() { this.Dispose(); }
            public void Dispose()
            {
                GC.SuppressFinalize(this);
                Interlocked.Exchange(ref _table, null)?.Unregister(_version);
            }
        }
    }
}
#endif
