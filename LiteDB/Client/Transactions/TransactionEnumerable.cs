using System;
using System.Collections;
using System.Collections.Generic;

namespace LiteDB
{
    /// <summary>Includes deserialization and iterator cleanup in each public operation.</summary>
    internal sealed class TransactionEnumerable<T> : IEnumerable<T>
    {
        private static readonly Func<TransactionEnumerable<T>, IEnumerator<T>> EnumeratorOf = query => new Enumerator(query._owner, query._source.GetEnumerator());
        private readonly LiteTransaction _owner;
        private readonly IEnumerable<T> _source;
        internal TransactionEnumerable(LiteTransaction owner, IEnumerable<T> source) { _owner = owner; _source = source; }
        public IEnumerator<T> GetEnumerator() => _owner.Run(this, EnumeratorOf, step: true);
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private sealed class Enumerator : IEnumerator<T>
        {
            // Cached delegates over the captured inner enumerator: no allocation per row (AS2-PERF-03).
            private static readonly Func<IEnumerator<T>, T> CurrentOf = inner => inner.Current;
            private static readonly Func<IEnumerator<T>, bool> MoveNextOf = inner => inner.MoveNext();
            private readonly LiteTransaction _owner;
            private readonly Action _validate;
            private IEnumerator<T> _inner;
            internal Enumerator(LiteTransaction owner, IEnumerator<T> inner) { _owner = owner; _inner = inner; _validate = Validate; }
            private IEnumerator<T> Inner => _inner ?? throw new ObjectDisposedException(nameof(IEnumerator<T>));
            private void Validate() { if (_inner == null) throw new ObjectDisposedException(nameof(IEnumerator<T>)); }
            public T Current { get { var inner = Inner; return _owner.Run(inner, CurrentOf, _validate, step: true); } }
            object IEnumerator.Current => Current;
            public bool MoveNext() { var inner = Inner; return _owner.Run(inner, MoveNextOf, _validate, step: true); }
            public void Reset() => throw new NotSupportedException();
            public void Dispose()
            {
                // The release may follow another thread's executing call of the handle.
                var inner = _inner;
                if (inner != null) _owner.DisposeBoundObject(() => _inner = null, inner.Dispose);
            }
        }
    }

    internal sealed class GuardedTransactionReader : IBsonDataReader
    {
        private static readonly Func<IBsonDataReader, BsonValue> CurrentOf = inner => inner.Current;
        private static readonly Func<(IBsonDataReader Inner, string Field), BsonValue> FieldOf = state => state.Inner[state.Field];
        private static readonly Func<IBsonDataReader, string> CollectionOf = inner => inner.Collection;
        private static readonly Func<IBsonDataReader, bool> HasValuesOf = inner => inner.HasValues;
        private static readonly Func<IBsonDataReader, bool> ReadOf = inner => inner.Read();
        private readonly LiteTransaction _owner;
        private readonly Action _validate;
        private IBsonDataReader _inner;
        internal GuardedTransactionReader(LiteTransaction owner, IBsonDataReader inner) { _owner = owner; _inner = inner; _validate = Validate; }
        private IBsonDataReader Inner => _inner ?? throw new ObjectDisposedException(nameof(IBsonDataReader));
        private void Validate() { if (_inner == null) throw new ObjectDisposedException(nameof(IBsonDataReader)); }
        public BsonValue Current { get { var inner = Inner; return _owner.Run(inner, CurrentOf, _validate, step: true); } }
        public BsonValue this[string field] { get { var inner = Inner; return _owner.Run((inner, field), FieldOf, _validate, step: true); } }
        public string Collection { get { var inner = Inner; return _owner.Run(inner, CollectionOf, _validate, step: true); } }
        public bool HasValues { get { var inner = Inner; return _owner.Run(inner, HasValuesOf, _validate, step: true); } }
        public bool Read() { var inner = Inner; return _owner.Run(inner, ReadOf, _validate, step: true); }
        public void Dispose()
        {
            var inner = _inner;
            if (inner != null) _owner.DisposeBoundObject(() => _inner = null, inner.Dispose);
        }
    }
}
