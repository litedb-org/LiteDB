using System;
using System.Collections.Generic;

namespace LiteDB.Engine
{
    /// <summary>
    /// Build an owned BSON document from a compact payload: all of it, or only the selected root fields.
    /// Other fields are still validated.
    /// </summary>
    internal struct CompactDocumentDecoder : ICompactDocumentConsumer
    {
        // Larger documents and arrays grow as they decode, so a damaged count cannot reserve much memory.
        private const int InitialCapacity = 1024;

        private readonly HashSet<string> _selected;

        internal CompactDocumentDecoder(HashSet<string> fields)
        {
            Result = null;
            _selected = fields == null || fields.Count == 0 ? null
                : ReferenceEquals(fields.Comparer, StringComparer.OrdinalIgnoreCase) ? fields
                : new HashSet<string>(fields, StringComparer.OrdinalIgnoreCase);
        }

        internal BsonDocument Result { get; private set; }

        public void Read(CompactDocumentReader reader) => Result = _selected == null ? ReadDocument(reader) : ReadSelected(reader, _selected);

        private static BsonDocument ReadSelected(CompactDocumentReader reader, HashSet<string> selected)
        {
            var fields = reader.EnterDocument();
            var result = BsonDocument.WithCapacity(Math.Min(fields.Count, selected.Count));
            while (fields.MoveNext())
            {
                var name = fields.Name;
                if (selected.Contains(name)) result.Add(name, ReadValue(reader, reader.ReadType()));
                else reader.SkipValue();
            }
            return result;
        }

        private static BsonDocument ReadDocument(CompactDocumentReader reader)
        {
            var fields = reader.EnterDocument(callerRefusesDuplicates: true);
            var result = BsonDocument.WithCapacity(Math.Min(fields.Count, InitialCapacity));
            while (fields.MoveNext())
            {
                var name = fields.Name;
                var value = ReadValue(reader, reader.ReadType());
                if (result.ContainsKey(name)) throw CompactDocumentFields.Duplicate();
                result.Add(name, value);
            }
            return result;
        }

        /// <summary>Read a value whose type was already read.</summary>
        internal static BsonValue ReadValue(CompactDocumentReader reader, BsonType type)
        {
            switch (type)
            {
                case BsonType.Document: return ReadDocument(reader);
                case BsonType.Array:
                    var items = reader.EnterArray();
                    var values = new List<BsonValue>(Math.Min(items.Count, InitialCapacity));
                    while (items.MoveNext()) values.Add(ReadValue(reader, reader.ReadType()));
                    return new BsonArray(values, true);
                case BsonType.Int32: return reader.ReadInt32();
                case BsonType.Int64: return reader.ReadInt64();
                case BsonType.Double: return reader.ReadDouble();
                case BsonType.Decimal: return reader.ReadDecimal();
                case BsonType.String: return reader.ReadString();
                case BsonType.Binary: return reader.ReadBinary();
                case BsonType.Guid: return reader.ReadGuid();
                case BsonType.ObjectId: return reader.ReadObjectId();
                case BsonType.Boolean: return reader.ReadBoolean();
                case BsonType.DateTime:
                    var date = reader.ReadDateTime(out var storedLocal);
                    return storedLocal ? BsonValue.FromStoredDate(date) : date;
                case BsonType.Vector: return new BsonVector(reader.ReadVector());
                case BsonType.Null: return BsonValue.Null;
                case BsonType.MinValue: return BsonValue.MinValue;
                case BsonType.MaxValue: return BsonValue.MaxValue;
                default: throw CompactDocumentReader.UnknownType();
            }
        }
    }
}
