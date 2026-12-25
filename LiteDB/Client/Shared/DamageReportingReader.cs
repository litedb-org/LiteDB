using System;

namespace LiteDB
{
    /// <summary>Shows each error of a snapshot reader to its connection before the caller gets it.</summary>
    internal sealed class DamageReportingReader : IBsonDataReader
    {
        private readonly IBsonDataReader _reader;
        private readonly Func<Exception, bool> _onError;

        /// <param name="onError">Runs as an exception filter and returns false.</param>
        internal DamageReportingReader(IBsonDataReader reader, Func<Exception, bool> onError)
        {
            _reader = reader;
            _onError = onError;
        }

        internal IBsonDataReader InnerReader => _reader;

        public BsonValue this[string field] => _reader[field];

        public string Collection => _reader.Collection;

        public BsonValue Current => _reader.Current;

        public bool HasValues => _reader.HasValues;

        public bool Read()
        {
            try
            {
                return _reader.Read();
            }
            catch (Exception ex) when (_onError(ex))
            {
                throw;
            }
        }

        public void Dispose() => _reader.Dispose();
    }
}
