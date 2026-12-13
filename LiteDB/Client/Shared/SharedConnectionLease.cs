using System;
using System.Collections.Generic;
using System.Threading;
using LiteDB.Engine;
using LiteDB.Vector;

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
    /// a call in flight and disposes the connection for real. No parking is built yet: every release
    /// disposes the connection, exactly as disposing the connection itself did before.
    /// </remarks>
    internal sealed class SharedConnectionLease : ILiteEngine
    {
        private readonly SharedEngine _engine;
        private int _inFlight;
        private int _released;
        private int _release;

        internal SharedConnectionLease(SharedEngine engine)
        {
            _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        }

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

        /// <summary>
        /// Releases the lease. The first release decides how it found the lease (no call in flight,
        /// or a call in flight, including one of the disposing thread's own); every release then
        /// disposes the connection, as disposing it directly did, so a later or concurrent release
        /// still returns only once the connection is closed.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                this.Stage("dispose-released");
                var release = Volatile.Read(ref _inFlight) != 0 ? SharedLeaseRelease.InFlight : SharedLeaseRelease.Idle;
                Volatile.Write(ref _release, (int)release);
            }
            // No parking yet: an idle release disposes the connection as well.
            _engine.Dispose();
        }
    }
}
