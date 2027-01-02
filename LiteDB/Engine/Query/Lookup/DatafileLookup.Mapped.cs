using System;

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
            catch (Exception ex) when (ReadFailure.Mark(ex)) { throw; }
            finally { reader.Dispose(); }
        }

        /// <summary>
        /// Load a mapped row before the filter has judged it. Null when a stored value cannot be decoded: the filter
        /// may reject such a row, and if it does not, <see cref="LoadResult"/> reads it again and reports the damage.
        /// Any other failure is reported here. A page that cannot be read could be readable the next time, and the
        /// failure would be lost.
        /// </summary>
        internal MappedRow TryLoadRow(PageAddress rawId)
        {
            try
            {
                return (MappedRow)this.LoadResult(rawId);
            }
            catch (Exception ex) when (!_data.IsReadingPage && IsUndecodable(ex)) { return null; }
        }

        /// <summary>
        /// What the decoders throw for a stored value. They do not support an unknown BSON type, for some of which the
        /// filter has another error.
        /// </summary>
        private static bool IsUndecodable(Exception ex) => DocumentStorageCodec.IsDamage(ex) || ex is NotSupportedException;
    }
}
