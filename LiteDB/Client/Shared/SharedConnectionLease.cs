using System;
using System.Collections.Generic;
using System.Threading;
using LiteDB.Engine;
using LiteDB.Vector;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    /// <summary>How a lease's first <see cref="SharedConnectionLease.Dispose"/> found it.</summary>
    internal enum SharedLeaseRelease
    {
        /// <summary>Not released yet.</summary>
        None = 0,
        /// <summary>No call of this lease was in flight: the connection may later be offered for parking.</summary>
        Idle = 1,
        /// <summary>A call of this lease was in flight (another thread's, or the disposing thread's own):
        /// the connection is always disposed for real.</summary>
        InFlight = 2,
    }

    /// <summary>
    /// The hold one <see cref="LiteDatabase"/> opened from a connection string has on its Shared
    /// connection. Objects created from the database (collections, storage, query builders) reach
    /// the connection only through this lease, so once it is released none of them can reach the
    /// connection again, even after the connection outlives the lease.
    /// </summary>
    /// <remarks>
    /// Ordering rule: a call increments <c>_inFlight</c> and then reads <c>_released</c>; a release
    /// sets <c>_released</c> and then reads <c>_inFlight</c>. Both first steps are interlocked (full
    /// fences), so at least one side sees the other: either the call is refused, or the release sees
    /// a call in flight and disposes the connection for real. A release with no call in flight may
    /// park the connection in its idle participant (Shared linger, design 6.2), where a later lease
    /// with equal settings adopts it; the released lease never reaches it again.
    /// </remarks>
    internal sealed class SharedConnectionLease : ILiteEngine, Utils.ICallReports
    {
        // Another database that adopts the connection of a released lease has a record of its own.
        private readonly SharedCallFailure _calls;

        void Utils.ICallReports.Failed(Exception error) => _calls.Failed(error);


        private readonly SharedEngine _engine;
        // The settings the connection was constructed from; null: never parked (linger off, a caller
        // delegate or stream, or a connection not opened from a connection string).
        private readonly EngineSettingsFingerprint _fingerprint;
        private int _inFlight;
        private int _released;
        private int _release;
        // The first release, when it may park: set once it parked or disposed.
        private readonly ManualResetEventSlim _releaseDone = new ManualResetEventSlim(false);
        private volatile Thread _releaser;
        private volatile bool _parked;
        // Set before the release when the database could not settle its transaction handles: never park.
        private int _refusePark;

        internal SharedConnectionLease(SharedEngine engine, EngineSettingsFingerprint fingerprint = null)
        {
            _engine = engine ?? throw new ArgumentNullException(nameof(engine));
            _fingerprint = fingerprint;
            _calls = engine.CallFailure;
        }

        /// <summary>
        /// The lease of a Shared connection opened from a connection string: the connection parked in
        /// the file's idle participant when its settings are equal (design 6.3), else a new one.
        /// </summary>
        internal static SharedConnectionLease Open(EngineSettings settings)
        {
            // Linger off: no fingerprint, nothing of connection reuse runs (I10).
            var fingerprint = settings.SharedLinger > 0 ? settings.LingerFingerprint() : null;
            var adopted = fingerprint == null ? null : SharedEngine.TryAdopt(settings, fingerprint);
            return new SharedConnectionLease(adopted ?? new SharedEngine(settings), fingerprint);
        }

        /// <summary>The connection was parked by this lease's release.</summary>
        internal bool Parked => _parked;

        /// <summary>The leased connection.</summary>
        internal SharedEngine Engine => _engine;

        /// <summary>The engine behind a lease, or <paramref name="engine"/> itself.</summary>
        internal static ILiteEngine Unwrap(ILiteEngine engine) => engine is SharedConnectionLease lease ? lease._engine : engine;

        internal bool Released => Volatile.Read(ref _released) != 0;

        /// <summary>What the first release saw.</summary>
        internal SharedLeaseRelease Release => (SharedLeaseRelease)Volatile.Read(ref _release);

#if DEBUG || TESTING
        /// <summary>Tests: "call-counted" (a call incremented the in-flight count and has not read the
        /// released flag), "call-admitted" (the call passed the check and is about to reach the
        /// connection), "dispose-released" (the first release set the flag and has not read the
        /// in-flight count).</summary>
        internal static Action<string, SharedConnectionLease> LeaseStage;
#endif

        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        private void Stage(string stage)
        {
#if DEBUG || TESTING
            Utils.Reachability.FaultPoint("LeaseStage");
            LeaseStage?.Invoke(stage, this);
#endif
        }

        private void Enter()
        {
            Interlocked.Increment(ref _inFlight);
            this.Stage("call-counted");
            if (Volatile.Read(ref _released) != 0)
            {
                Interlocked.Decrement(ref _inFlight);
                throw new ObjectDisposedException(nameof(SharedEngine));
            }
            this.Stage("call-admitted");
        }

        private void Exit() => Interlocked.Decrement(ref _inFlight);

        public int Checkpoint()
        { this.Enter(); try { return _engine.Checkpoint(); } finally { this.Exit(); } }

        public long Rebuild(RebuildOptions options)
        { this.Enter(); try { return _engine.Rebuild(options); } finally { this.Exit(); } }

        public bool BeginTrans()
        { this.Enter(); try { return _engine.BeginTrans(); } finally { this.Exit(); } }

        public bool Commit()
        { this.Enter(); try { return _engine.Commit(); } finally { this.Exit(); } }

        public bool Rollback()
        { this.Enter(); try { return _engine.Rollback(); } finally { this.Exit(); } }

        public IBsonDataReader Query(string collection, Query query)
        { this.Enter(); try { return _engine.Query(collection, query); } finally { this.Exit(); } }

        public int Insert(string collection, IEnumerable<BsonDocument> docs, BsonAutoId autoId)
        { this.Enter(); try { return _engine.Insert(collection, docs, autoId); } finally { this.Exit(); } }

        public int Update(string collection, IEnumerable<BsonDocument> docs)
        { this.Enter(); try { return _engine.Update(collection, docs); } finally { this.Exit(); } }

        public int UpdateMany(string collection, BsonExpression transform, BsonExpression predicate)
        { this.Enter(); try { return _engine.UpdateMany(collection, transform, predicate); } finally { this.Exit(); } }

        public int Upsert(string collection, IEnumerable<BsonDocument> docs, BsonAutoId autoId)
        { this.Enter(); try { return _engine.Upsert(collection, docs, autoId); } finally { this.Exit(); } }

        public int Delete(string collection, IEnumerable<BsonValue> ids)
        { this.Enter(); try { return _engine.Delete(collection, ids); } finally { this.Exit(); } }

        public int DeleteMany(string collection, BsonExpression predicate)
        { this.Enter(); try { return _engine.DeleteMany(collection, predicate); } finally { this.Exit(); } }

        public bool DropCollection(string name)
        { this.Enter(); try { return _engine.DropCollection(name); } finally { this.Exit(); } }

        public bool RenameCollection(string name, string newName)
        { this.Enter(); try { return _engine.RenameCollection(name, newName); } finally { this.Exit(); } }

        public bool EnsureIndex(string collection, string name, BsonExpression expression, bool unique)
        { this.Enter(); try { return _engine.EnsureIndex(collection, name, expression, unique); } finally { this.Exit(); } }

        public bool EnsureVectorIndex(string collection, string name, BsonExpression expression, VectorIndexOptions options)
        { this.Enter(); try { return _engine.EnsureVectorIndex(collection, name, expression, options); } finally { this.Exit(); } }

        public bool DropIndex(string collection, string name)
        { this.Enter(); try { return _engine.DropIndex(collection, name); } finally { this.Exit(); } }

        public BsonValue Pragma(string name)
        { this.Enter(); try { return _engine.Pragma(name); } finally { this.Exit(); } }

        public bool Pragma(string name, BsonValue value)
        { this.Enter(); try { return _engine.Pragma(name, value); } finally { this.Exit(); } }

        /// <summary>Begins a phase 4 transaction handle on the leased connection, under the ordering rule.</summary>
        internal SharedEngine.SharedHandleLease BeginHandle()
        { this.Enter(); try { return _engine.BeginHandle(); } finally { this.Exit(); } }

        /// <summary>
        /// Releases the lease and disposes the connection for real, never parking it: the database could not
        /// settle its transaction handles (design v2.3 section 8, D8), so nothing of it is offered for reuse.
        /// </summary>
        internal void DisposeWithoutParking()
        {
            Volatile.Write(ref _refusePark, 1);
            this.Dispose();
        }

        /// <summary>
        /// Releases the lease. The first release decides how it found the lease (no call in flight,
        /// or a call in flight, including one of the disposing thread's own). With no call in flight
        /// and a fingerprint it may park the connection; otherwise, and whenever parking is refused, it
        /// disposes the connection as disposing it directly did. A later or concurrent release returns
        /// once the first has parked or closed the connection, and never disposes a parked one; if the
        /// first has not decided within <see cref="SharedEngine.DisposeCallWait"/>, it returns without
        /// disposing.
        /// </summary>
        public void Dispose()
        {
            // A listener may want a lock of a thread that waits for this release: reports go out after it.
            using var reports = CloseReports.Defer();
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _releaser = Thread.CurrentThread;
                SharedLeaseRelease release;
                try
                {
                    this.Stage("dispose-released");
                    release = Volatile.Read(ref _inFlight) != 0 ? SharedLeaseRelease.InFlight : SharedLeaseRelease.Idle;
                    Volatile.Write(ref _release, (int)release);
                }
                catch { UninterruptedLock.Set(_releaseDone); throw; }
                if (release == SharedLeaseRelease.Idle && _fingerprint != null && Volatile.Read(ref _refusePark) == 0)
                {
                    try { _parked = _engine.ReleaseFromLease(_fingerprint); }
                    finally { UninterruptedLock.Set(_releaseDone); }
                    return;
                }
                UninterruptedLock.Set(_releaseDone);
                _engine.Dispose();
                return;
            }
            // A later release: wait for the first to decide, unless this is its own thread (re-entry).
            // The first release owns the outcome: past the bound it may still park the connection, or
            // another database may have adopted it, so a late release that times out returns without
            // disposing (as SharedEngine.AwaitDisposeCompletion does for a later engine Dispose).
            if (!ReferenceEquals(_releaser, Thread.CurrentThread) && !UninterruptedLock.Wait(_releaseDone, SharedEngine.DisposeCallWait)) return;
            if (_parked) return;
            _engine.Dispose();
        }
    }
}
