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

                if (_values[field].IsPresent) throw CompactDocumentFields.Duplicate();
                this.ReadValue(cursor, field, _values.Fields.Nested(field));
                next = field + 1;
            }
        }

        /// <summary>Read a nested entity. The cursor refuses repeated names itself.</summary>
        private void ReadFields(CompactDocumentReader cursor, MappedFields entity, int first)
        {
            var fields = cursor.EnterDocument();
            var next = 0;

            while (fields.MoveNext())
            {
                var field = entity.Find(fields.Name, next);
                if (field < 0)
                {
                    cursor.SkipValue();
                    continue;
                }

                _values.BeginField(first + field);
                this.ReadValue(cursor, first + field, entity.Nested(field));
                next = field + 1;
            }
        }

        private void ReadItems(CompactDocumentReader cursor, int array, MappedFields entity)
        {
            var items = cursor.EnterArray();
            _values.BeginItems(array);
            var item = 0;
            while (items.MoveNext())
            {
                item = _values.AddItem(array, item);
                this.ReadValue(cursor, item, entity);
            }
        }

        /// <summary>
        /// Read the value at a position. <paramref name="entity"/> has the fields to read of a document; without it
        /// a document becomes a complete object.
        /// </summary>
        private void ReadValue(CompactDocumentReader cursor, int position, MappedFields entity)
        {
            var type = cursor.ReadType();
            if (type == BsonType.Array)
            {
                this.ReadItems(cursor, position, entity);
                return;
            }

            if (type == BsonType.Document && entity != null)
            {
                this.ReadFields(cursor, entity, _values.AddEntity(position, entity));
                return;
            }

            ref var value = ref _values.Edit(position);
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
                case BsonType.DateTime:
                    var date = cursor.ReadDateTime(out var storedLocal);
                    value.Set(date, storedLocal);
                    return;
                default: value.SetBson(CompactDocumentDecoder.ReadValue(cursor, type)); return;
            }
        }
    }
}
