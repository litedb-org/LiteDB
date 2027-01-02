using LiteDB.Utils;
using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Vector;

namespace LiteDB
{
    /// <summary>
    /// The engine seen by ordinary database objects. A mapper or input callback running inside a
    /// transaction handle's operation must not inherit that handle: each call clears the binding.
    /// </summary>
    internal sealed class UnboundEngine : ILiteEngine, ICallReports
    {
        private readonly ILiteEngine _inner;
        private readonly TransactionHandles _handles;
        // A Shared connection keeps its own.
        private readonly SharedCallFailure _failures;
        internal UnboundEngine(ILiteEngine inner, TransactionHandles handles = null)
        {
            _inner = inner;
            _handles = handles;
            _failures = (inner as LiteEngine)?.CallFailure;
        }
        public void Failed(Exception error) => _inner.Report(error);
        private T Call<T>(Func<T> action)
        {
            // A transaction handle whose end fails has to know whether an error is on its way (#2803).
            this.ThrowIfClosed();
            T result = default;
            ExceptionDispatchInfo failure = null; // thrown after the catch block, see NestingGuard
            try { result = TransactionContext.Unbound(action); }
            catch (Exception error) { _failures?.Failed(error); failure = ExceptionDispatchInfo.Capture(error); }
            failure?.Throw();
            _failures?.Succeeded();
            return result;
        }
        private void ThrowIfClosed()
        {
            if (_handles?.IsClosed != true) return;
            // The connection does not see this one.
            var closed = LiteException.EngineDisposed();
            _inner.Report(closed);
            throw closed;
        }
        public int Checkpoint()
        { return Call(() => _inner.Checkpoint()); }
        public long Rebuild(RebuildOptions options)
        { return Call(() => _inner.Rebuild(options)); }
        public bool BeginTrans()
        { return Call(() => _inner.BeginTrans()); }
        public bool Commit()
        { return Call(() => _inner.Commit()); }
        public bool Rollback()
        {
            // A call of a catch block, which often throws again: it leaves the last error as it is.
            if (_handles?.IsClosed == true) throw LiteException.EngineDisposed();
            try { return TransactionContext.Unbound(() => _inner.Rollback()); }
            catch (Exception error) { _failures?.Failed(error); throw; }
        }
        public IBsonDataReader Query(string collection, Query query) => this.Query(collection, query, null);

        /// <summary>
        /// Run a query for a generated collection, which maps each <see cref="MappedRow"/> it gets instead of a
        /// document. Only LiteDB's own local engine returns them; every other engine sees an ordinary query.
        /// </summary>
        internal static IBsonDataReader Query(ILiteEngine engine, string collection, Query query, MappedFields mappedFields) =>
            engine is UnboundEngine unbound ? unbound.Query(collection, query, mappedFields) :
            engine is TransactionEngine bound ? bound.Query(collection, query, mappedFields) : engine.Query(collection, query);

        private IBsonDataReader Query(string collection, Query query, MappedFields mappedFields)
        {
            // What Call does, without a closure for every query.
            this.ThrowIfClosed();
            IBsonDataReader reader = null;
            ExceptionDispatchInfo failure = null;
            try
            {
                using (TransactionContext.MaskBinding())
                {
                    reader = mappedFields != null && _inner.GetType() == typeof(LiteEngine)
                        ? ((LiteEngine)_inner).Query(collection, query, mappedFields)
                        : _inner.Query(collection, query);
                }
            }
            catch (Exception error) { _failures?.Failed(error); failure = ExceptionDispatchInfo.Capture(error); }
            failure?.Throw();
            _failures?.Succeeded();
            return new Reader(reader, _failures);
        }

        public int Insert(string collection, IEnumerable<BsonDocument> docs, BsonAutoId autoId)
        { return Call(() => _inner.Insert(collection, docs, autoId)); }
        public int Update(string collection, IEnumerable<BsonDocument> docs)
        { return Call(() => _inner.Update(collection, docs)); }
        public int UpdateMany(string collection, BsonExpression transform, BsonExpression predicate)
        { return Call(() => _inner.UpdateMany(collection, transform, predicate)); }
        public int Upsert(string collection, IEnumerable<BsonDocument> docs, BsonAutoId autoId)
        { return Call(() => _inner.Upsert(collection, docs, autoId)); }
        public int Delete(string collection, IEnumerable<BsonValue> ids)
        { return Call(() => _inner.Delete(collection, ids)); }
        public int DeleteMany(string collection, BsonExpression predicate)
        { return Call(() => _inner.DeleteMany(collection, predicate)); }
        public bool DropCollection(string name)
        { return Call(() => _inner.DropCollection(name)); }
        public bool RenameCollection(string name, string newName)
        { return Call(() => _inner.RenameCollection(name, newName)); }
        public bool EnsureIndex(string collection, string name, BsonExpression expression, bool unique)
        { return Call(() => _inner.EnsureIndex(collection, name, expression, unique)); }
        public bool EnsureVectorIndex(string collection, string name, BsonExpression expression, VectorIndexOptions options)
        { return Call(() => _inner.EnsureVectorIndex(collection, name, expression, options)); }
        public bool DropIndex(string collection, string name)
        { return Call(() => _inner.DropIndex(collection, name)); }
        public BsonValue Pragma(string name)
        { return Call(() => _inner.Pragma(name)); }
        public bool Pragma(string name, BsonValue value)
        { return Call(() => _inner.Pragma(name, value)); }
        public void Dispose() => TransactionContext.Unbound(() => { _inner.Dispose(); return true; });

        private sealed class Reader : IBsonDataReader, IEndedReader, ICallReports
        {
            private readonly IBsonDataReader _inner;
            private readonly SharedCallFailure _failures;
            internal Reader(IBsonDataReader inner, SharedCallFailure failures) { _inner = inner; _failures = failures; }
            public BsonValue this[string field] { get { using (TransactionContext.MaskBinding()) return _inner[field]; } }
            public string Collection { get { using (TransactionContext.MaskBinding()) return _inner.Collection; } }
            public BsonValue Current { get { using (TransactionContext.MaskBinding()) return _inner.Current; } }
            public bool HasValues { get { using (TransactionContext.MaskBinding()) return _inner.HasValues; } }
            public bool Read()
            {
                using (TransactionContext.MaskBinding())
                {
                    var read = false;
                    ExceptionDispatchInfo failure = null; // thrown after the catch block, see NestingGuard
                    try { read = _inner.Read(); }
                    catch (Exception error) { _failures?.Failed(error); failure = ExceptionDispatchInfo.Capture(error); }
                    failure?.Throw();
                    _failures?.Succeeded();
                    return read;
                }
            }
            public void Dispose()
            {
                using (TransactionContext.MaskBinding())
                {
                    try { _inner.Dispose(); }
                    // As for a result of a Shared connection: the caller has the error of the call that ended the reading.
                    catch (Exception cleanup) when (_failures?.Current is Exception failed)
                    {
                        failed.Attach(SecondaryFailure.QueryRelease, cleanup);
                        this.StopOnDamage(cleanup);
                    }
                    // This is the first error, for the ends around this one.
                    catch (Exception error) { _failures?.Failed(error); throw; }
                }
            }
            public void Failed(Exception error)
            {
                if (_failures != null) _failures.Failed(error);
                else (_inner as ICallReports)?.Failed(error);
            }
            public void StopOnDamage(Exception cleanup) => (_inner as IEndedReader)?.StopOnDamage(cleanup);
        }
    }
}
