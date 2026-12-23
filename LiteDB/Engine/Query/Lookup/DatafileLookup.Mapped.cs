namespace LiteDB.Engine
{
    internal partial class DatafileLookup
    {
        private MappedFields _mappedFields;
        private MappedRow _row;

        /// <summary>From here on, <see cref="LoadResult"/> returns the mapped fields of a document instead of the document.</summary>
        internal void ReturnMappedRows(MappedFields fields) => _mappedFields = fields;

        /// <summary>
        /// Load what the query returns for a document. Filters and sort keys that need the document itself
        /// keep using <see cref="Load(PageAddress)"/>.
        /// </summary>
        internal BsonDocument LoadResult(PageAddress rawId)
        {
            if (_mappedFields == null) return this.Load(rawId);

            if (_row == null || _row.InUse) _row = new MappedRow(_mappedFields);

            var reader = this.GetMaterializer();
            try
            {
                reader.Reset(rawId);
                _row.Slots.Clear();
                _data.ReadMapped(reader, _row.Slots, _utcDate, rawId);
                _row.RawId = rawId;

                return _row;
            }
            finally { reader.Dispose(); }
        }
    }
}
