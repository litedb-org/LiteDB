using System.Collections.Generic;

namespace LiteDB
{
    /// <summary>
    /// Visits the elements of nested documents and arrays in stored order with a heap-allocated stack. Encoders use it
    /// where the thread's stack runs low, so that every document a released version stored can be written again.
    /// </summary>
    internal sealed class ContainerWalk
    {
        /// <summary>Ends circular references. A released version needed tens of megabytes of stack to write this depth.</summary>
        internal const int MaxLevels = 100_000;

        private sealed class Level
        {
            public BsonValue Container;
            public IEnumerator<KeyValuePair<string, BsonValue>> Elements;
            public int Count;
            public int Index = -1;
        }

        private readonly Stack<Level> _parents = new Stack<Level>();
        private Level _current;

        public ContainerWalk(BsonValue root)
        {
            _current = Open(root);
        }

        /// <summary>The document or array whose elements <see cref="Next"/> returns.</summary>
        public BsonValue Container => _current.Container;

        /// <summary>Index of the current array item, -1 in a document.</summary>
        public int ArrayIndex => _current.Elements == null ? _current.Index : -1;

        public bool IsLast => _current.Index == _current.Count - 1;

        /// <summary>Move to the next element of the current container; the key of an array item is null.</summary>
        public bool Next(out string key, out BsonValue value)
        {
            key = null;
            value = null;
            _current.Index++;

            if (_current.Elements == null)
            {
                if (_current.Index >= _current.Count) return false;
                value = _current.Container.AsArray.RawValue[_current.Index];
                return true;
            }

            if (!_current.Elements.MoveNext()) return false;
            key = _current.Elements.Current.Key;
            value = _current.Elements.Current.Value;
            return true;
        }

        /// <summary>Continue with the elements of <paramref name="container"/>, the current element.</summary>
        public void Enter(BsonValue container)
        {
            if (_parents.Count >= MaxLevels) throw LiteException.DocumentNestingStack();

            _parents.Push(_current);
            _current = Open(container);
        }

        /// <summary>Return to the container around the current one; false when that was the root.</summary>
        public bool Leave()
        {
            if (_parents.Count == 0) return false;

            _current = _parents.Pop();
            return true;
        }

        // new BsonValue(object) wraps a container in a plain value; the size is cached on the container itself.
        private static Level Open(BsonValue value)
        {
            if (value.IsArray) return new Level { Container = value.AsArray, Count = value.AsArray.Count };

            var document = value.AsDocument;
            return new Level { Container = document, Count = document.Count, Elements = document.GetElements().GetEnumerator() };
        }
    }
}
