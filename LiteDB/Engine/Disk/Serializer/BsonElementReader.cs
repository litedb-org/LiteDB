using System;
using System.Collections.Generic;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal static class BsonElementReader
    {
        /// <summary>
        /// Reads an element (key-value) from an reader
        /// </summary>
        internal static BsonValue Read(BufferReader reader, HashSet<string> remaining, bool utcDate, out string name,
            int containerDepth, long containerEnd)
        {
            var type = reader.ReadByte();

            if (remaining != null && remaining.Count == 0)
            {
                name = null;
                SkipCString(reader);
                SkipValue(reader, type, containerDepth, containerEnd);
                return null;
            }

            name = reader.ReadCString();

            // check if need skip this element
            if (remaining != null && !remaining.Contains(name))
            {
                SkipValue(reader, type, containerDepth, containerEnd);
                return null;
            }

            return ReadValue(reader, type, utcDate, containerDepth, containerEnd);
        }

        /// <summary>
        /// Reads the value of an element whose type and name were already read
        /// </summary>
        internal static BsonValue ReadValue(BufferReader reader, byte type, bool utcDate, int containerDepth, long containerEnd)
        {
            if (type == 0x03) // Document
            {
                return reader.ReadDocument(null, containerDepth + 1).GetValue();
            }
            else if (type == 0x04) // Array
            {
                return reader.ReadArray(containerDepth + 1).GetValue();
            }

            return ReadScalar(reader, type, utcDate, containerEnd);
        }

        /// <summary>
        /// Read the value of an element that is neither a document nor an array
        /// </summary>
        internal static BsonValue ReadScalar(BufferReader reader, byte type, bool utcDate, long containerEnd)
        {
            if (type == 0x01) // Double
            {
                return reader.ReadDouble();
            }
            else if (type == 0x02) // String
            {
                return ReadString(reader, containerEnd);
            }
            else if (type == 0x05) // Binary
            {
                var length = ReadBinaryHeader(reader, out var subType, containerEnd);
                var bytes = reader.ReadBytes(length);

                switch (subType)
                {
                    case 0x00: return bytes;
                    case 0x04: return new Guid(bytes);
                    default: throw new NotSupportedException("BSON binary subtype not supported");
                }
            }
            else if (type == 0x07) // ObjectId
            {
                return reader.ReadObjectId();
            }
            else if (type == 0x08) // Boolean
            {
                return reader.ReadBoolean();
            }
            else if (type == 0x09) // DateTime
            {
                var date = ReadInstant(reader);

                return utcDate || date.Kind != DateTimeKind.Utc ? date : BsonValue.FromStoredDate(date);
            }
            else if (type == 0x0A) // Null
            {
                return BsonValue.Null;
            }
            else if (type == 0x10) // Int32
            {
                return reader.ReadInt32();
            }
            else if (type == 0x12) // Int64
            {
                return reader.ReadInt64();
            }
            else if (type == 0x13) // Decimal
            {
                return reader.ReadDecimal();
            }
            else if (type == 0xFF) // MinKey
            {
                return BsonValue.MinValue;
            }
            else if (type == 0x7F) // MaxKey
            {
                return BsonValue.MaxValue;
            }
            else if (type == 0x64) // Vector
            {
                return reader.ReadVector();
            }

            throw new NotSupportedException("BSON type not supported");
        }

        internal static string ReadString(BufferReader reader, long containerEnd)
        {
            var length = reader.ReadInt32();
            ENSURE(length >= 1 && length <= MAX_DOCUMENT_SIZE, "string length exceeds the document limit");
            ENSURE(length <= containerEnd - reader.Position, "string payload exceeds its container boundary");
            var value = reader.ReadString(length - 1);
            ENSURE(reader.ReadByte() == 0, "string must end with a null terminator");
            return value;
        }

        internal static DateTime ReadInstant(BufferReader reader)
        {
            var ts = reader.ReadInt64();

            // MaxValue / MinValue sentinels #19; a damaged value beyond them clamps so the document stays readable #2930
            if (ts >= 253402300800000) return DateTime.MaxValue;
            if (ts <= -62135596800000) return DateTime.MinValue;

            return BsonValue.UnixEpoch.AddMilliseconds(ts);
        }

        internal static void SkipValue(BufferReader reader, byte type, int containerDepth, long containerEnd)
        {
            switch (type)
            {
                case 0x01: reader.ReadDouble(); return;
                case 0x02:
                    var stringLength = reader.ReadInt32();
                    ENSURE(stringLength >= 1 && stringLength <= MAX_DOCUMENT_SIZE,
                        "string length exceeds the document limit");
                    ENSURE(stringLength <= containerEnd - reader.Position,
                        "string payload exceeds its container boundary");
                    reader.Skip(stringLength - 1);
                    ENSURE(reader.ReadByte() == 0, "string must end with a null terminator");
                    return;
                case 0x03: reader.SkipDocument(containerDepth + 1); return;
                case 0x04: reader.SkipArray(containerDepth + 1); return;
                case 0x05:
                    var binaryLength = ReadBinaryHeader(reader, out _, containerEnd);
                    reader.Skip(binaryLength);
                    return;
                case 0x07: reader.ReadObjectId(); return;
                case 0x08: reader.ReadBoolean(); return;
                case 0x09: reader.ReadInt64(); return;
                case 0x0A:
                case 0x7F:
                case 0xFF: return;
                case 0x10: reader.ReadInt32(); return;
                case 0x12: reader.ReadInt64(); return;
                case 0x13: reader.ReadDecimal(); return;
                case 0x64:
                    reader.Skip(checked(reader.ReadUInt16() * 4));
                    return;
                default: throw new NotSupportedException("BSON type not supported");
            }
        }

        internal static int ReadBinaryHeader(BufferReader reader, out byte subtype, long containerEnd)
        {
            var length = reader.ReadInt32();
            ENSURE(length >= 0 && length <= MAX_DOCUMENT_SIZE, "binary length exceeds the document limit");
            subtype = reader.ReadByte();
            ENSURE(subtype == 0x00 || subtype == 0x04, "binary subtype is not supported");
            ENSURE(subtype != 0x04 || length == 16, "GUID binary value must contain 16 bytes");
            ENSURE(length <= containerEnd - reader.Position, "binary payload exceeds its container boundary");
            return length;
        }

        internal static void SkipCString(BufferReader reader)
        {
            while (reader.ReadByte() != 0) { }
        }

    }
}
