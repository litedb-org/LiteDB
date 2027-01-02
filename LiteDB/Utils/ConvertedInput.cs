using System;
using System.Collections;
using System.Collections.Generic;

namespace LiteDB.Utils
{
    /// <summary>
    /// What a conversion makes of each of the caller's items, as input of a statement. When it fails, the items are not
    /// ended here: the statement does that, and attaches an error of their end (#2803). SelectMany leaves that to the
    /// statement on .NET, but not on .NET Framework, where it is a foreach that lets the end replace the first error.
    /// </summary>
    internal sealed class ConvertedInput<T, TResult> : IEnumerable<TResult>
    {
        private readonly IEnumerable<T> _source;
        private readonly Func<T, IEnumerable<TResult>> _convert;

        internal ConvertedInput(IEnumerable<T> source, Func<T, IEnumerable<TResult>> convert)
        {
            _source = source;
            _convert = convert;
        }

        public IEnumerator<TResult> GetEnumerator() => new Enumerator(this);

        IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();

        private sealed class Enumerator : IEnumerator<TResult>
        {
            private readonly ConvertedInput<T, TResult> _input;
            private IEnumerator<T> _items;
            private IEnumerator<TResult> _results;

            internal Enumerator(ConvertedInput<T, TResult> input) => _input = input;

            public TResult Current => _results.Current;

            object IEnumerator.Current => this.Current;

            public bool MoveNext()
            {
                if (_items == null) _items = _input._source.GetEnumerator();
                // The rest of the last item's results runs before the next item is taken.
                while (_results == null || !_results.MoveNext())
                {
                    if (!_items.MoveNext()) return false;
                    _results = _input._convert(_items.Current).GetEnumerator();
                }
                return true;
            }

            public void Dispose()
            {
                try { _results?.Dispose(); }
                finally { _items?.Dispose(); }
            }

            public void Reset() => throw new NotSupportedException();
        }
    }
}
