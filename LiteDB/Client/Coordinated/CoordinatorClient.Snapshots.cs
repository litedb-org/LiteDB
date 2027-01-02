#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Threading;
using LiteDB.Engine;
using LiteDB.Utils;
using static LiteDB.Client.Coordinated.CoordinatorProtocol;

namespace LiteDB.Client.Coordinated
{
    /// <summary>
    /// Direct reads. The client keeps its latest snapshot engine and reuses it while the
    /// status page shows the same coordinator and read version, without any round trip.
    /// A new snapshot is opened without asking the coordinator: register a lease for the
    /// published version, open, and accept only if no structural change overlapped (see
    /// docs/experimental-coordinator.md for the argument). Otherwise, or without a status
    /// page, the coordinator grants one over IPC. An idle cached snapshot is released so
    /// its lease cannot hold back WAL reclamation indefinitely.
    /// </summary>
    internal sealed partial class CoordinatorClient
    {
        private static readonly TimeSpan SnapshotIdle = TimeSpan.FromMilliseconds(500);
        private const int HandshakeAttempts = 3;

        // Guarded by _leaseLock.
        private Snapshot _current;
        private Timer _idle;

        internal int PageHits;
        internal int Refreshes;
        internal int RefreshRejects;
        internal int HandshakeOpens;
        internal int HandshakeRejects;
        internal int GrantOpens;

#if DEBUG || TESTING
        /// <summary>Test hook: runs at each handshake step ("page-read", "lease-registered", "engine-opened", "grant-received").</summary>
        internal Action<string> HandshakeStage;

        /// <summary>Negative-control switch: accept a snapshot without re-reading the page after opening it.</summary>
        internal bool UnsafeSkipRecheck;

        /// <summary>Negative-control switch: advance a snapshot although reclaimed slots were reused since its scan.</summary>
        internal bool UnsafeIgnoreReuse;

        /// <summary>Debug mode: compare every advanced snapshot with a freshly opened one at the same version.</summary>
        internal bool VerifyRefresh;

        internal int VerifiedRefreshes;
#endif

        internal bool HasCachedSnapshot
        {
            get { lock (_leaseLock) return _current != null; }
        }

        /// <summary>
        /// Query a direct read-only snapshot, or return null when the coordinator is too
        /// busy to grant one quickly or the lease cannot be registered.
        /// </summary>
        internal IBsonDataReader TryQueryDirect(string collection, Query query)
        {
            // Inside a streamed operation only the coordinator sees what the operation wrote. Before its first
            // write a snapshot shows the same, and keeps copying a collection from being buffered as a whole.
            // The coordinator does not run vector queries for a client, so those see committed documents only.
            if (this.ThreadSession()?.HasNestedWrites == true && !OnlyLocal(collection, query)) return null;

            Snapshot snapshot;
            lock (_leaseLock)
            {
                snapshot = this.AcquireSnapshot();
                if (snapshot == null) return null;
                snapshot.Readers++;
            }
            Interlocked.Increment(ref DirectReads);
            try
            {
                var reader = snapshot.Engine.Query(collection, query);
                return new SharedDataReader(reader, () => this.Release(snapshot));
            }
            catch
            {
                this.Release(snapshot);
                throw;
            }
        }

        /// <summary>Caller holds <c>_leaseLock</c>.</summary>
        private Snapshot AcquireSnapshot()
        {
            // Dispose unmaps the page under the same lock. Another thread that notices a lost coordinator disposes
            // this client too: the read then starts again with the next one.
            if (Volatile.Read(ref _disposed) != 0) throw new CoordinatorLostException(null);
            if (_page != null && _page.TryRead(out var status) && status.Instance != 0)
            {
                var current = _current;
                // Same coordinator and version: nothing committed since. The cached
                // snapshot's lease also rules out a WAL truncation (Resets) meanwhile.
                if (current != null && current.Instance == status.Instance && current.Resets == status.Resets &&
                    current.Version == status.Version)
                {
                    Interlocked.Increment(ref PageHits);
                    current.LastUse = DateTime.UtcNow;
                    return current;
                }
                if (current != null && this.TryRefresh(current, status))
                {
                    Interlocked.Increment(ref Refreshes);
                    current.LastUse = DateTime.UtcNow;
                    return current;
                }
                for (var attempt = 0; attempt < HandshakeAttempts; attempt++)
                {
                    var opened = this.TryHandshake(status);
                    if (opened != null) return this.Install(opened, ref HandshakeOpens);
                    Interlocked.Increment(ref HandshakeRejects);
                    if (!_page.TryRead(out status) || status.Instance == 0) break;
                }
            }
            return this.GrantOverIpc();
        }

        /// <summary>
        /// Open a snapshot at the published version without the coordinator. Accepted only
        /// if the page shows the same coordinator, an even (unchanged) structural counter and
        /// no WAL reset after the open, and the engine opened at exactly that version.
        /// </summary>
        private Snapshot TryHandshake(CoordinatorStatus before)
        {
            if (!before.Quiet) return null;
            this.Stage("page-read");
            var version = checked((int)before.Version);
            IDisposable lease;
            try { lease = _registry.RegisterUnscanned(version); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            // The lease file exists before the page is re-read (see the proof).
            Interlocked.MemoryBarrier();
            this.Stage("lease-registered");
            LiteEngine engine = null;
            try
            {
                engine = this.OpenSnapshotEngine();
                this.Stage("engine-opened");
                Interlocked.MemoryBarrier();
                if (this.Rechecked(before) && engine.ReadVersion == version)
                {
                    var accepted = new Snapshot(engine, lease, version, before);
                    engine = null;
                    lease = null;
                    return accepted;
                }
                return null;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            // A concurrent commit can tear the frame being written: the read-only
            // recovery then stops early, which the version check above rejects.
            catch (LiteException) { return null; }
            finally
            {
                engine?.Dispose();
                lease?.Dispose();
            }
        }

        /// <summary>
        /// Advance an idle cached snapshot by reading only the WAL frames appended since
        /// its last scan. Allowed while the page shows the same coordinator, structural
        /// counter, WAL resets and slot-reuse epoch as at that scan: then every newer frame
        /// was appended after it. A failed attempt may leave the engine partially advanced,
        /// so the snapshot is retired and a new one opened.
        /// </summary>
        private bool TryRefresh(Snapshot current, CoordinatorStatus status)
        {
            if (current.Readers != 0 || current.Retired || !status.Quiet || status.Version <= current.Version ||
                status.Instance != current.Instance || status.Structural != current.Structural ||
                status.Resets != current.Resets || !SameReuse(status, current)) return false;
            var version = checked((int)status.Version);
            IDisposable lease;
            try { lease = _registry.RegisterUnscanned(version); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            Interlocked.MemoryBarrier();
            this.Stage("refresh-lease");
            var advanced = false;
            try
            {
                var reached = current.Engine.AdvanceSnapshot();
                this.Stage("refreshed");
                Interlocked.MemoryBarrier();
                advanced = reached == version && this.Rechecked(status);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (LiteException) { }
            if (!advanced)
            {
                Interlocked.Increment(ref RefreshRejects);
                lease.Dispose();
                _current = null;
                Retire(current);
                return false;
            }
            current.Advance(version, lease);
            this.VerifyAdvanced(current);
            return true;
        }

        private bool SameReuse(CoordinatorStatus status, Snapshot current)
        {
#if DEBUG || TESTING
            if (UnsafeIgnoreReuse) return true;
#endif
            return status.ReuseEpoch == current.ReuseEpoch;
        }

        private void VerifyAdvanced(Snapshot snapshot)
        {
#if DEBUG || TESTING
            if (!VerifyRefresh) return;
            using var fresh = this.OpenSnapshotEngine();
            // Only comparable while nothing newer was committed; the new lease protects the version.
            if (fresh.ReadVersion != snapshot.Version) return;
            var expected = fresh.DescribeSnapshot();
            var actual = snapshot.Engine.DescribeSnapshot();
            if (expected != actual)
                throw new InvalidOperationException("An advanced coordinator snapshot differs from a fresh open:" +
                    Environment.NewLine + actual + Environment.NewLine + expected);
            Interlocked.Increment(ref VerifiedRefreshes);
#endif
        }

        private bool Rechecked(CoordinatorStatus before)
        {
#if DEBUG || TESTING
            if (UnsafeSkipRecheck) return true;
#endif
            return _page.TryRead(out var after) && after.Instance == before.Instance &&
                after.Structural == before.Structural && after.Resets == before.Resets;
        }

        private Snapshot GrantOverIpc()
        {
            var stream = this.GetLeaseStream();
            BsonDocument grant;
            try { grant = this.ExchangeLease(stream, new BsonDocument { ["op"] = "snapshot", ["have"] = _current?.Version ?? -1 }); }
            catch (Exception ex) when (IsPipeFailure(ex)) { throw new CoordinatorLostException(ex); }
            if (grant.ContainsKey("same"))
            {
                _current.LastUse = DateTime.UtcNow;
                return _current;
            }
            if (grant.ContainsKey("busy")) return null;
            this.Stage("grant-received");

            var version = grant["v"].AsInt32;
            IDisposable lease = null;
            LiteEngine engine = null;
            var opened = false;
            var confirmed = false;
            // The gate is closed, so the page is stable: record its identity for the fast path.
            var status = default(CoordinatorStatus);
            var published = _page != null && _page.TryRead(out status) && status.Version == version;
            try
            {
                // Lease first: the file outlives the coordinator, which may die now.
                lease = _registry.Register(version);
                engine = this.OpenSnapshotEngine();
                if (engine.ReadVersion != version)
                    throw new LiteException(0, $"Coordinated snapshot opened at version {engine.ReadVersion}, expected {version}.");
                opened = true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally
            {
                // The coordinator keeps its gate closed until this answer, or until the grant
                // times out. The snapshot is protected only if the gate stayed closed until the
                // lease existed, which the coordinator confirms: without the confirmation (an
                // expired grant ends the session) a checkpoint may already have missed the lease.
                try
                {
                    var answer = this.ExchangeLease(stream, new BsonDocument { ["op"] = opened ? "opened" : "abort" }, reply: opened);
                    if (opened) confirmed = answer.ContainsKey("held");
                }
                catch (Exception ex) when (IsPipeFailure(ex) || ex is ThreadInterruptedException) { UninterruptedLock.HandBack(ex); }
                finally
                {
                    if (!confirmed)
                    {
                        engine?.Dispose();
                        lease?.Dispose();
                    }
                }
            }
            if (!confirmed) return null;
            // Without a matching page the fast path and refresh never apply to it.
            return this.Install(new Snapshot(engine, lease, version, published ? status : default), ref GrantOpens);
        }

        /// <summary>
        /// Without a complete exchange, also of an interrupted thread, the connection is closed: the next
        /// reader must not read this answer, and the coordinator must not wait for this reader.
        /// </summary>
        private BsonDocument ExchangeLease(Stream stream, BsonDocument request, bool reply = true)
        {
            var completed = false;
            BsonDocument answer = null;
            try
            {
                Write(stream, request);
                if (reply) answer = Read(stream);
                completed = true;
            }
            finally { if (!completed) this.DropLeaseStream(); }
            return reply ? Result(answer).AsDocument : null;
        }

        private LiteEngine OpenSnapshotEngine()
        {
            var settings = _settings.Clone();
            // The snapshot is read-only, but the connection's own answer to a legacy file stands.
            settings.LegacyIndexScan = _settings.LegacyIndexScan;
            settings.ReadOnly = true;
            settings.Upgrade = false;
            settings.AutoRebuild = false;
            settings.SharedReadSnapshot = true;
            settings.BypassDirectHost = true;
            return new LiteEngine(settings);
        }

        private Snapshot Install(Snapshot snapshot, ref int counter)
        {
            Retire(_current);
            _current = snapshot;
            Interlocked.Increment(ref SnapshotOpens);
            Interlocked.Increment(ref counter);
            _idle ??= new Timer(this.OnIdle, null, SnapshotIdle, SnapshotIdle);
            return snapshot;
        }

        private void Stage(string name)
        {
#if DEBUG || TESTING
            HandshakeStage?.Invoke(name);
#endif
        }

        private void Release(Snapshot snapshot)
        {
            using (UninterruptedLock.Enter(_leaseLock))
            {
                snapshot.Readers--;
                snapshot.LastUse = DateTime.UtcNow;
                if (snapshot.Retired && snapshot.Readers == 0) snapshot.Close();
            }
        }

#if DEBUG || TESTING
        /// <summary>Test hook: tests that count refreshes keep an idle snapshot instead of retiring it.</summary>
        internal static volatile bool KeepIdleSnapshots;
#endif

        private void OnIdle(object state)
        {
#if DEBUG || TESTING
            if (KeepIdleSnapshots) return;
#endif
            // A call that holds the lock can wait for the coordinator. The next tick tries again: ticks that
            // queue up behind it would use up the threads of the pool.
            if (!Monitor.TryEnter(_leaseLock)) return;
            using var reports = LiteDB.Client.Shared.CloseReports.Defer();
            try
            {
                var snapshot = _current;
                if (snapshot == null || snapshot.Readers > 0 || DateTime.UtcNow - snapshot.LastUse < SnapshotIdle) return;
                _current = null;
                Retire(snapshot);
            }
            finally { Monitor.Exit(_leaseLock); }
        }

        /// <summary>Caller holds <c>_leaseLock</c>. Open readers close their snapshot when they finish.</summary>
        private void CloseSnapshots()
        {
            Shared.SharedBackground.End(_idle);
            _idle = null;
            Retire(_current);
            _current = null;
        }

        private static void Retire(Snapshot snapshot)
        {
            if (snapshot == null) return;
            snapshot.Retired = true;
            if (snapshot.Readers == 0) snapshot.Close();
        }

        private sealed class Snapshot
        {
            /// <param name="opened">The page before the engine scanned the WAL; default without a page.</param>
            internal Snapshot(LiteEngine engine, IDisposable lease, int version, CoordinatorStatus opened)
            {
                this.Engine = engine;
                this.Lease = lease;
                this.Version = version;
                this.Instance = opened.Instance;
                this.Structural = opened.Structural;
                this.ReuseEpoch = opened.ReuseEpoch;
                this.Resets = opened.Resets;
                this.LastUse = DateTime.UtcNow;
            }

            internal LiteEngine Engine { get; }
            internal IDisposable Lease { get; private set; }
            internal int Version { get; private set; }
            // Zero when the page was unavailable: the fast path and refresh never match it.
            internal long Instance { get; }
            internal long Structural { get; }
            internal long ReuseEpoch { get; }
            internal long Resets { get; }

            /// <summary>Move to a newer version, whose lease was registered before the advance.</summary>
            internal void Advance(int version, IDisposable lease)
            {
                var previous = this.Lease;
                this.Version = version;
                this.Lease = lease;
                previous.Dispose();
            }
            internal int Readers;
            internal bool Retired;
            internal DateTime LastUse;
            private bool _closed;

            internal void Close()
            {
                if (_closed) return;
                _closed = true;
                try { this.Engine.Dispose(); }
                finally { this.Lease.Dispose(); }
            }
        }
    }
}
#endif
