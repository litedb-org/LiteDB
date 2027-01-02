namespace LiteDB.Engine
{
    /// <summary>
    /// Items of one compact array in stored order. The consumer must read or skip each item before
    /// moving on. Mutable: keep it in a local; an outdated copy is refused.
    /// </summary>
    internal struct CompactArrayItems
    {
        private readonly CompactDocumentReader _reader;
        private readonly uint _parent;
        private uint _stamp;
        private int _left;

        internal CompactArrayItems(CompactDocumentReader reader, uint parent, uint stamp, int count)
        {
            _reader = reader;
            _parent = parent;
            _stamp = stamp;
            _left = Count = count;
        }

        /// <summary>Number of items the payload claims to have. Do not reserve memory for all of them.</summary>
        internal int Count { get; }

        internal bool MoveNext()
        {
            if (_left == 0)
            {
                _reader.Leave(_stamp, _parent);
                return false;
            }
            _stamp = _reader.Advance(_stamp);
            _left--;
            return true;
        }
    }
}
