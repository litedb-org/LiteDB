using LiteDB.Utils;
using System;
using System.Collections.Generic;
using LiteDB.Engine;

namespace LiteDB
{
    /// <summary>The engine seen by a handle's collections: every call runs inside that handle.</summary>
    internal sealed class TransactionEngine : EngineFacade, ICallReports
    {
        private readonly LiteTransaction _owner;
        internal TransactionEngine(LiteTransaction owner) : base(null) { _owner = owner; }
        public void Failed(Exception error) => _owner.Failed(error);
        protected override ILiteEngine Inner => _owner.Storage;
        protected override T Invoke<T>(Func<T> action) => _owner.Dispatch(action);
        public override int Insert(string collection, IEnumerable<BsonDocument> docs, BsonAutoId autoId) => base.Insert(collection, _owner.Calls.Input(docs), autoId);
        public override int Update(string collection, IEnumerable<BsonDocument> docs) => base.Update(collection, _owner.Calls.Input(docs));
        public override int Upsert(string collection, IEnumerable<BsonDocument> docs, BsonAutoId autoId) => base.Upsert(collection, _owner.Calls.Input(docs), autoId);
        public override int Delete(string collection, IEnumerable<BsonValue> ids) => base.Delete(collection, _owner.Calls.Input(ids));
        public override IBsonDataReader Query(string collection, Query query) => _owner.Query(collection, query);

        /// <summary>A query of a generated collection; see <see cref="UnboundEngine.Query(ILiteEngine, string, Query, MappedFields)"/>.</summary>
        internal IBsonDataReader Query(string collection, Query query, MappedFields mappedFields) => _owner.Query(collection, query, mappedFields);

        private static NotSupportedException Unsupported() => new NotSupportedException("Use the transaction handle for completion; nested transactions, maintenance and pragma changes are not transaction-bound operations.");
        public override bool BeginTrans() => throw Unsupported();
        public override bool Commit() => throw Unsupported();
        public override bool Rollback() => throw Unsupported();
        public override int Checkpoint() => throw Unsupported();
        public override long Rebuild(RebuildOptions options) => throw Unsupported();
        public override bool Pragma(string name, BsonValue value) => throw Unsupported();
        public override void Dispose() => throw Unsupported();
    }

    /// <summary>A reader owned by its handle; the handle closes it on completion.</summary>
    internal sealed class TransactionReader : IBsonDataReader, IEndedReader, ICallReports
    {
        // Cached delegates: a streamed row allocates no closure (AS2-PERF-03).
        private static readonly Func<TransactionReader, BsonValue> CurrentOf = reader => reader.Reader.Current;
        private static readonly Func<(TransactionReader Reader, string Field), BsonValue> FieldOf = state => state.Reader.Reader[state.Field];
        private static readonly Func<TransactionReader, string> CollectionOf = reader => reader.Reader.Collection;
        private static readonly Func<TransactionReader, bool> HasValuesOf = reader => reader.Reader.HasValues;
        private static readonly Func<TransactionReader, bool> ReadOf = reader => reader.Reader.Read();
        private readonly LiteTransaction _owner;
        private IBsonDataReader _inner, _closed;
        internal TransactionReader(LiteTransaction owner, IBsonDataReader inner) { _owner = owner; _inner = inner; }
        private IBsonDataReader Reader => _inner ?? throw new ObjectDisposedException(nameof(IBsonDataReader));
        public BsonValue Current => _owner.Dispatch(this, CurrentOf, authorizeEngine: false);
        public BsonValue this[string field] => _owner.Dispatch((this, field), FieldOf, authorizeEngine: false);
        public string Collection => _owner.Dispatch(this, CollectionOf, authorizeEngine: false);
        public bool HasValues => _owner.Dispatch(this, HasValuesOf, authorizeEngine: false);
        public bool Read() => _owner.Dispatch(this, ReadOf, authorizeEngine: false);
        public void Dispose() { if (_inner != null) _owner.ReleaseReader(this); }
        internal void Close()
        {
            var inner = _inner;
            _inner = null;
            _closed = inner;
            inner?.Dispose();
        }
        public void Failed(Exception error) => _owner.Failed(error);
        public void StopOnDamage(Exception cleanup) => (_closed as IEndedReader)?.StopOnDamage(cleanup);
    }
}
