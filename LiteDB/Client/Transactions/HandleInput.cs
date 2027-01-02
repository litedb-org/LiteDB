using System;
using System.Collections;
using System.Collections.Generic;

namespace LiteDB
{
    /// <summary>
    /// The input of a statement of a transaction handle. The engine asks for the next document only when it is done with
    /// the one before, so the caller's sequence runs as client code. When the sequence fails it is not ended here, as an
    /// iterator would do: the statement does that, attaches an error of the end, and stops the engine when that is a
    /// damaged file (#2803).
    /// </summary>
    internal sealed class HandleInput<T> : IEnumerable<T>
    {
        private readonly HandleCallScope _scope;
        private readonly IEnumerable<T> _source;

        internal HandleInput(HandleCallScope scope, IEnumerable<T> source)
        {
            _scope = scope;
            _source = source;
        }

        public IEnumerator<T> GetEnumerator() => new Enumerator(this);

        IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();

        private sealed class Enumerator : IEnumerator<T>
        {
            private readonly HandleInput<T> _input;
            private IEnumerator<T> _items;

            internal Enumerator(HandleInput<T> input) => _input = input;

            public T Current { get; private set; }

            object IEnumerator.Current => this.Current;

            public bool MoveNext()
            {
                var scope = _input._scope;
                scope.InClientCode = true;
                try
                {
                    if (_items == null) _items = _input._source.GetEnumerator();
                    var next = _items.MoveNext();
                    scope.ThrowIfNestedFailed();
                    this.Current = next ? _items.Current : default;
                    return next;
                }
                finally { scope.InClientCode = false; }
            }

            public void Dispose()
            {
                var items = _items;
                _items = null;
                if (items == null) return;
                _input._scope.InClientCode = true;
                try { items.Dispose(); }
                finally { _input._scope.InClientCode = false; }
            }

            public void Reset() => throw new NotSupportedException();
        }
    }
}
