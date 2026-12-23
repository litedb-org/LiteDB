namespace LiteDB.Engine
{
    /// <summary>
    /// Reads the mapped fields of a compact document. The cursor validates the other fields too, so it refuses
    /// the same payloads as decoding the whole document.
    /// </summary>
    internal readonly struct MappedCompactDecoder : ICompactDocumentConsumer
    {
        private readonly MappedValues _values;

        internal MappedCompactDecoder(MappedValues values) => _values = values;

        public void Read(CompactDocumentReader cursor)
        {
            var fields = cursor.EnterDocument(callerRefusesDuplicates: true);
            var next = 0;

            while (fields.MoveNext())
            {
                var name = fields.Name;
                var field = _values.Fields.Find(name, next);

                if (field < 0)
                {
                    if (fields.HasOwnNames && !_values.AddUnmapped(name)) throw CompactDocumentFields.Duplicate();
                    cursor.SkipValue();
                    continue;
                }

                ref var value = ref _values[field];
                if (value.IsPresent) throw CompactDocumentFields.Duplicate();

                var type = cursor.ReadType();
                if (type == BsonType.Array) this.ReadItems(cursor, ref value);
                else ReadValue(cursor, type, ref value);
                next = field + 1;
            }
        }

        private void ReadItems(CompactDocumentReader cursor, ref MappedValue array)
        {
            var items = cursor.EnterArray();
            _values.BeginItems(ref array);
            while (items.MoveNext()) ReadValue(cursor, cursor.ReadType(), ref _values.AddItem());
            _values.EndItems(ref array);
        }

        /// <summary>Read a value. An array inside an array becomes a complete object.</summary>
        private static void ReadValue(CompactDocumentReader cursor, BsonType type, ref MappedValue value)
        {
            switch (type)
            {
                case BsonType.Null: value.Set(BsonType.Null); return;
                case BsonType.Int32: value.SetBits(type, cursor.ReadInt32()); return;
                case BsonType.Int64: value.SetBits(type, cursor.ReadInt64()); return;
                case BsonType.Double: value.Set(cursor.ReadDouble()); return;
                case BsonType.Decimal: value.Set(cursor.ReadDecimal()); return;
                case BsonType.String: value.SetObject(type, cursor.ReadString()); return;
                case BsonType.Binary: value.SetObject(type, cursor.ReadBinary()); return;
                case BsonType.ObjectId: value.SetObject(type, cursor.ReadObjectId()); return;
                case BsonType.Guid: value.Set(cursor.ReadGuid()); return;
                case BsonType.Boolean: value.SetBits(type, cursor.ReadBoolean() ? 1 : 0); return;
                case BsonType.DateTime: value.Set(cursor.ReadDateTime()); return;
                default: value.SetBson(CompactDocumentDecoder.ReadValue(cursor, type)); return;
            }
        }
    }
}
