using System;

namespace LiteDB.Engine
{
    internal sealed partial class BorrowedDocumentReader
    {
        private readonly DataService _data;

        /// <summary>
        /// Decode only the registered paths of a compact document. Every other value is validated
        /// while it is skipped, so damage anywhere in the document fails the query like a full decode.
        /// </summary>
        private void ReadCompact(int discriminator, PageAddress address, ulong active, BorrowedValueBuffer values)
        {
            var consumer = new CompactPaths(this, active, values);
            _reader.Compact.Read(discriminator, _data.ReadSchemas, _utcDate, _data.CollectionName, address, ref consumer);
        }

        private struct CompactPaths : ICompactDocumentConsumer
        {
            private readonly BorrowedDocumentReader _owner;
            private readonly ulong _active;
            private readonly BorrowedValueBuffer _values;
            private ulong _found;

            internal CompactPaths(BorrowedDocumentReader owner, ulong active, BorrowedValueBuffer values)
            {
                _owner = owner;
                _active = active;
                _values = values;
                _found = 0;
            }

            public void Read(CompactDocumentReader cursor) => _owner.ReadCompactDocument(cursor, _active, 0, _values, ref _found);
        }

        private void ReadCompactDocument(CompactDocumentReader reader, ulong active, int depth,
            BorrowedValueBuffer values, ref ulong found)
        {
            var fields = reader.EnterDocument();

            while (fields.MoveNext())
            {
                var name = fields.Name;
                var terminal = 0UL;
                var children = 0UL;

                for (var bits = active; bits != 0; bits &= bits - 1)
                {
                    var index = TrailingZeroCount(bits);
                    var segments = _paths[index].Segments;

                    // Names are decoded, so this is the comparison an owned document uses and
                    // Unicode names need no fallback.
                    if (!string.Equals(segments[depth], name, StringComparison.OrdinalIgnoreCase)) continue;

                    if (segments.Length == depth + 1) terminal |= 1UL << index;
                    else children |= 1UL << index;
                }

                var type = reader.ReadType();

                if (type == BsonType.Document && children != 0)
                {
                    this.SetTerminalTypes(terminal, BsonType.Document, values, ref found);
                    this.ReadCompactDocument(reader, children, depth + 1, values, ref found);
                }
                else if (terminal != 0)
                {
                    this.SetTerminalValues(terminal, ReadCompactValue(reader, type), values, ref found);
                }
                else
                {
                    reader.SkipValue();
                }
            }
        }

        private static BorrowedBsonValue ReadCompactValue(CompactDocumentReader reader, BsonType type)
        {
            switch (type)
            {
                case BsonType.Null: return BorrowedBsonValue.Null;
                case BsonType.Int32: return BorrowedBsonValue.FromInt32(reader.ReadInt32());
                case BsonType.Int64: return BorrowedBsonValue.FromInt64(reader.ReadInt64());
                case BsonType.Double: return BorrowedBsonValue.FromDouble(reader.ReadDouble());
                case BsonType.Decimal: return BorrowedBsonValue.FromDecimal(reader.ReadDecimal());
                case BsonType.String: return BorrowedBsonValue.FromString(reader.ReadString());
                case BsonType.Guid: return BorrowedBsonValue.FromGuid(reader.ReadGuid());
                case BsonType.Boolean: return BorrowedBsonValue.FromBoolean(reader.ReadBoolean());
                case BsonType.DateTime:
                    var date = reader.ReadDateTime(out var storedLocal);
                    return storedLocal ? BorrowedBsonValue.FromStoredDate(date) : BorrowedBsonValue.FromDateTime(date);
                default:
                    // Containers, binary, object ids and vectors keep only their type, as for BSON.
                    reader.SkipValue();
                    return BorrowedBsonValue.FromType(type);
            }
        }
    }
}
