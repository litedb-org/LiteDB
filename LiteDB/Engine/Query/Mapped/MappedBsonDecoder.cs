using System;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Reads the mapped fields of a document stored as BSON. It checks and refuses the same things as
    /// <see cref="BufferReader.ReadDocument"/> for the whole document, also in fields the entity does not have.
    /// </summary>
    internal static class MappedBsonDecoder
    {
        private const byte StringType = 0x02;
        private const byte DocumentType = 0x03;
        private const byte ArrayType = 0x04;

        internal static void Read(BufferReader reader, int length, bool utcDate, MappedValues values) =>
            ReadFields(reader, length, utcDate, values, values.Fields, 0, 1);

        private static void ReadFields(BufferReader reader, int length, bool utcDate, MappedValues values, MappedFields fields, int first, int containerDepth)
        {
            ENSURE(length >= 5 && length <= MAX_DOCUMENT_SIZE,
                "document length must include its header and terminator and stay within the document limit");
            var end = (long)reader.Position + length - 5;
            ENSURE(end <= int.MaxValue, "document length exceeds the supported buffer range");

            var next = 0;

            while (reader.Position < end)
            {
                var type = reader.ReadByte();
                var field = next < fields.Count && reader.TrySkipCString(fields.AsciiName(next))
                    ? next : fields.Find(reader.ReadCString(), next);

                if (field < 0)
                {
                    SkipUnmapped(reader, type, utcDate, containerDepth, end);
                    continue;
                }

                // A repeated name replaces the earlier value, as in a document.
                values.BeginField(first + field);
                ReadValue(reader, type, utcDate, values, first + field, fields.Nested(field), containerDepth, end);
                next = field + 1;
            }

            ENSURE(reader.Position == end, "document element exceeds its declared container boundary");
            ENSURE(reader.ReadByte() == 0, "document must end with a null terminator");
        }

        private static void ReadItems(BufferReader reader, bool utcDate, MappedValues values, int array, MappedFields entity, int containerDepth)
        {
            reader.EnsureNesting(containerDepth);
            var length = reader.ReadInt32();
            ENSURE(length >= 5 && length <= MAX_DOCUMENT_SIZE,
                "array length must include its header and terminator and stay within the document limit");
            var end = (long)reader.Position + length - 5;
            ENSURE(end <= int.MaxValue, "array length exceeds the supported buffer range");

            values.BeginItems(array);
            var item = 0;
            while (reader.Position < end)
            {
                var type = reader.ReadByte();
                reader.SkipStrictCString();
                item = values.AddItem(array, item);
                ReadValue(reader, type, utcDate, values, item, entity, containerDepth, end);
            }

            ENSURE(reader.Position == end, "array element exceeds its declared container boundary");
            ENSURE(reader.ReadByte() == 0, "array must end with a null terminator");
        }

        /// <summary>
        /// Read the value at a position. <paramref name="entity"/> has the fields to read of a document; without it
        /// a document becomes a complete object.
        /// </summary>
        private static void ReadValue(BufferReader reader, byte type, bool utcDate, MappedValues values, int position, MappedFields entity, int containerDepth, long containerEnd)
        {
            if (type == ArrayType || (type == DocumentType && entity != null))
            {
                // released versions stored arrays of any depth
                var lowStack = NestingGuard.Enter();
                try
                {
                    if (type == ArrayType) ReadItems(reader, utcDate, values, position, entity, containerDepth + 1);
                    else ReadEntity(reader, utcDate, values, position, entity, containerDepth + 1);
                }
                finally
                {
                    if (lowStack) NestingGuard.Exit();
                }
                return;
            }

            ref var value = ref values.Edit(position);
            switch (type)
            {
                case 0x01: value.Set(reader.ReadDouble()); return;
                case StringType: value.SetObject(BsonType.String, BsonElementReader.ReadString(reader, containerEnd)); return;
                case 0x05:
                    var length = BsonElementReader.ReadBinaryHeader(reader, out var subtype, containerEnd);
                    if (subtype == 0x04) value.Set(reader.ReadGuid());
                    else value.SetObject(BsonType.Binary, reader.ReadBytes(length));
                    return;
                case 0x07: value.SetObject(BsonType.ObjectId, reader.ReadObjectId()); return;
                case 0x08: value.SetBits(BsonType.Boolean, reader.ReadBoolean() ? 1 : 0); return;
                case 0x09:
                    var date = BsonElementReader.ReadInstant(reader);
                    value.Set(date, !utcDate && date.Kind == DateTimeKind.Utc);
                    return;
                case 0x0A: value.Set(BsonType.Null); return;
                case 0x10: value.SetBits(BsonType.Int32, reader.ReadInt32()); return;
                case 0x12: value.SetBits(BsonType.Int64, reader.ReadInt64()); return;
                case 0x13: value.Set(reader.ReadDecimal()); return;
                default: value.SetBson(BsonElementReader.ReadValue(reader, type, utcDate, containerDepth, containerEnd)); return;
            }
        }

        private static void ReadEntity(BufferReader reader, bool utcDate, MappedValues values, int position, MappedFields entity, int containerDepth)
        {
            reader.EnsureNesting(containerDepth);
            ReadFields(reader, reader.ReadInt32(), utcDate, values, entity, values.AddEntity(position, entity), containerDepth);
        }

        /// <summary>Skip a field the entity does not have, refusing what decoding it would refuse.</summary>
        private static void SkipUnmapped(BufferReader reader, byte type, bool utcDate, int containerDepth, long containerEnd)
        {
            switch (type)
            {
                case StringType:
                    var length = reader.ReadInt32();
                    ENSURE(length >= 1 && length <= MAX_DOCUMENT_SIZE, "string length exceeds the document limit");
                    ENSURE(length <= containerEnd - reader.Position, "string payload exceeds its container boundary");
                    if (!reader.TrySkipStrictString(length - 1)) reader.ReadString(length - 1);
                    ENSURE(reader.ReadByte() == 0, "string must end with a null terminator");
                    return;
                case DocumentType:
                case ArrayType:
                case 0x64:
                    // Skipping a container does not decode its names and texts, and skipping a vector runs into the
                    // end of the stored blocks elsewhere than reading it. Read these and drop the result.
                    BsonElementReader.ReadValue(reader, type, utcDate, containerDepth, containerEnd);
                    return;
                default:
                    BsonElementReader.SkipValue(reader, type, containerDepth, containerEnd);
                    return;
            }
        }
    }
}
