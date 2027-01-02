#if NET8_0_OR_GREATER
using System;

namespace LiteDB.Client.Coordinated
{
    /// <summary>
    /// A result of the coordinator with the ReadTransform of this client, which runs as in the reader of an engine:
    /// once for each document that is read, and for the first one before the first Read.
    /// </summary>
    internal sealed class TransformingDataReader : IBsonDataReader
    {
        private readonly IBsonDataReader _reader;
        private readonly Func<string, BsonValue, BsonValue> _transform;
        private bool _isFirst;

        internal TransformingDataReader(IBsonDataReader reader, Func<string, BsonValue, BsonValue> transform)
        {
            _reader = reader;
            _transform = transform;
            _isFirst = reader.Read();
            if (_isFirst) this.Current = this.Transform();
        }

        public BsonValue this[string field] => this.Current.AsDocument[field] ?? BsonValue.Null;

        public string Collection => _reader.Collection;

        public BsonValue Current { get; private set; }

        public bool HasValues => _reader.HasValues;

        public bool Read()
        {
            if (_isFirst)
            {
                _isFirst = false;
                return true;
            }
            if (!_reader.Read()) return false;
            this.Current = this.Transform();
            return true;
        }

        public void Dispose() => _reader.Dispose();

        private BsonValue Transform()
        {
            var value = _reader.Current;
            var result = _transform(this.Collection, value);
            if (value is BsonDocument source && result is BsonDocument target)
                target.IsProjectionValue = source.IsProjectionValue;
            return result;
        }
    }
}
#endif
