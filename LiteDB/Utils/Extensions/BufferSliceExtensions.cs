using System;
using System.Linq;
using System.Text;
using LiteDB.Engine;
using static LiteDB.Constants;

namespace LiteDB
{
    internal static partial class BufferSliceExtensions
    {
        #region Read Extensions

        public static bool ReadBool(this BufferSlice buffer, int offset)
        {
            buffer.EnsureReadable();
            return buffer.Array[buffer.Offset + offset] != 0;
        }

        public static byte ReadByte(this BufferSlice buffer, int offset)
        {
            buffer.EnsureReadable();
            return buffer.Array[buffer.Offset + offset];
        }

        public static Int16 ReadInt16(this BufferSlice buffer, int offset)
        {
            buffer.EnsureReadable();
            return BitConverter.ToInt16(buffer.Array, buffer.Offset + offset);
        }

        public static UInt16 ReadUInt16(this BufferSlice buffer, int offset)
        {
            buffer.EnsureReadable();
            return BitConverter.ToUInt16(buffer.Array, buffer.Offset + offset);
        }

        public static Int32 ReadInt32(this BufferSlice buffer, int offset)
        {
            buffer.EnsureReadable();
            return BitConverter.ToInt32(buffer.Array, buffer.Offset + offset);
        }

        public static UInt32 ReadUInt32(this BufferSlice buffer, int offset)
        {
            buffer.EnsureReadable();
            return BitConverter.ToUInt32(buffer.Array, buffer.Offset + offset);
        }

        public static float ReadSingle(this BufferSlice buffer, int offset)
        {
            buffer.EnsureReadable();
            return BitConverter.ToSingle(buffer.Array, buffer.Offset + offset);
        }

        public static Int64 ReadInt64(this BufferSlice buffer, int offset)
        {
            buffer.EnsureReadable();
            return BitConverter.ToInt64(buffer.Array, buffer.Offset + offset);
        }

        public static double ReadDouble(this BufferSlice buffer, int offset)
        {
            buffer.EnsureReadable();
            return BitConverter.ToDouble(buffer.Array, buffer.Offset + offset);
        }

        public static Decimal ReadDecimal(this BufferSlice buffer, int offset)
        {
            var a = buffer.ReadInt32(offset);
            var b = buffer.ReadInt32(offset + 4);
            var c = buffer.ReadInt32(offset + 8);
            var d = buffer.ReadInt32(offset + 12);
            return new Decimal(new int[] { a, b, c, d });
        }

        public static ObjectId ReadObjectId(this BufferSlice buffer, int offset)
        {
            buffer.EnsureReadable();
            var span = new ReadOnlySpan<byte>(buffer.Array, buffer.Offset + offset, 12);

            return ReadObjectId(span);
        }

        internal static ObjectId ReadObjectId(ReadOnlySpan<byte> span)
        {
            ReadObjectId(span, out var timestamp, out var machine, out var pid, out var increment);

            return new ObjectId(timestamp, machine, pid, increment);
        }

        internal static void ReadObjectId(ReadOnlySpan<byte> span, out int timestamp, out int machine, out short pid, out int increment)
        {
            ENSURE(span.Length >= 12, "span must contain at least 12 bytes");

            timestamp =
                (span[0] << 24) |
                (span[1] << 16) |
                (span[2] << 8) |
                span[3];

            machine =
                (span[4] << 16) |
                (span[5] << 8) |
                span[6];

            pid = (short)((span[7] << 8) | span[8]);

            increment =
                (span[9] << 16) |
                (span[10] << 8) |
                span[11];
        }

        public static byte[] ReadBytes(this BufferSlice buffer, int offset, int count)
        {
            buffer.EnsureReadable();
            var bytes = new byte[count];

            Buffer.BlockCopy(buffer.Array, buffer.Offset + offset, bytes, 0, count);

            return bytes;
        }

        public static DateTime ReadDateTime(this BufferSlice buffer, int offset)
        {
            var ticks = buffer.ReadInt64(offset);

            // damaged ticks beyond the DateTime range clamp so the index node stays readable #2930
            if (ticks <= 0) return DateTime.MinValue;
            if (ticks >= 3155378975999999999) return DateTime.MaxValue;

            return new DateTime(ticks, DateTimeKind.Utc);
        }

        public static float[] ReadVector(this BufferSlice buffer, int offset)
        {
            buffer.EnsureReadable();
            var count = buffer.ReadUInt16(offset); 
            offset += 2; // move offset to first float
            ENSURE(count * 4 <= buffer.Count - offset, "vector length exceeds the buffer segment");
            var vector = new float[count];
            for (var i = 0; i < count; i++)
            {
                vector[i] = BitConverter.ToSingle(buffer.Array, buffer.Offset + offset + (i * 4));
            }
            return vector;
        }

        public static PageAddress ReadPageAddress(this BufferSlice buffer, int offset)
        {
            return new PageAddress(buffer.ReadUInt32(offset), buffer[offset + 4]);
        }

        public static string ReadString(this BufferSlice buffer, int offset, int count)
        {
            buffer.EnsureReadable();
            return Encoding.UTF8.GetString(buffer.Array, buffer.Offset + offset, count);
        }

        /// <summary>
        /// Read string with \0 on end. Returns full string length (including \0 char)
        /// </summary>
        public static string ReadCString(this BufferSlice buffer, int offset, out int length)
        {
            buffer.EnsureReadable();
            length = buffer.Count - buffer.Offset - offset;

            for (var i = offset + buffer.Offset; i < buffer.Count; i++)
            {
                if (buffer[i] == '\0')
                {
                    length = i - buffer.Offset - offset + 1; // +1 for \0
                    break;
                }
            }

            return Encoding.UTF8.GetString(buffer.Array, buffer.Offset + offset, length - 1);
        }

        /// <summary>
        /// Read any BsonValue. Use 1 byte for data type, 1 byte for length (optional), 0-255 bytes to value. 
        /// For document or array, use BufferReader
        /// </summary>
        public static BsonValue ReadIndexKey(this BufferSlice buffer, int offset)
        {
            var typeByte = buffer[offset++];

            // Vector (100) does not fit in the 6 type bits used by string/binary lengths
            if (typeByte == (byte)BsonType.Vector)
            {
                ENSURE(offset + 2 <= buffer.Count, "index key exceeds its index node");

                var vector = buffer.ReadVector(offset);

                // an index node is allocated for exactly this key, so bytes left over mean a damaged length
                ENSURE(offset + 2 + (vector.Length * 4) == buffer.Count, "vector length does not match the index node");

                return vector;
            }

            // MinValue, MaxValue and Null can end the slice with their type byte
            ExtendedLengthHelper.ReadLength(typeByte, offset < buffer.Count ? buffer[offset] : (byte)0, out var type, out var len);

            EnsureIndexKeyFits(buffer, offset, type, len);

            switch (type)
            {
                case BsonType.Null: return BsonValue.Null;

                case BsonType.Int32: return buffer.ReadInt32(offset);
                case BsonType.Int64: return buffer.ReadInt64(offset);
                case BsonType.Double: return buffer.ReadDouble(offset);
                case BsonType.Decimal: return buffer.ReadDecimal(offset);

                case BsonType.String:
                    offset++; // for byte length
                    buffer.EnsureReadable();
                    // Every release writes valid UTF-8: do not replace damaged bytes with a key that no document has
                    return StringEncoding.UTF8.GetString(buffer.Array, buffer.Offset + offset, len);

                case BsonType.Document:
                    using (var r = new BufferReader(buffer, true))
                    {
                        r.Skip(offset); // skip first byte for value.Type
                        return r.ReadDocument().GetValue();
                    }
                case BsonType.Array:
                    using (var r = new BufferReader(buffer, true))
                    {
                        r.Skip(offset); // skip first byte for value.Type
                        return r.ReadArray().GetValue();
                    }

                case BsonType.Binary:
                    offset++; // for byte length
                    return buffer.ReadBytes(offset, len);
                case BsonType.ObjectId: return buffer.ReadObjectId(offset);
                case BsonType.Guid: return buffer.ReadGuid(offset);

                case BsonType.Boolean: return buffer[offset] != 0;
                case BsonType.DateTime: return BsonValue.FromDecodedDateTime(buffer.ReadDateTime(offset));

                case BsonType.MinValue: return BsonValue.MinValue;
                case BsonType.MaxValue: return BsonValue.MaxValue;

                default: throw LiteException.InvalidDatafileState($"index key has unknown type {(byte)type}");
            }
        }

        /// <summary>
        /// The array behind the slice continues with other segments and pages: a damaged type or length would read them.
        /// </summary>
        private static void EnsureIndexKeyFits(BufferSlice buffer, int offset, BsonType type, int length)
        {
            var available = buffer.Count - offset;
            int required;

            switch (type)
            {
                case BsonType.Int32: required = 4; break;
                case BsonType.Int64:
                case BsonType.Double:
                case BsonType.DateTime: required = 8; break;
                case BsonType.ObjectId: required = 12; break;
                case BsonType.Decimal:
                case BsonType.Guid: required = 16; break;
                case BsonType.Boolean: required = 1; break;
                case BsonType.String:
                case BsonType.Binary: required = 1 + length; break; // byte length
                default: return; // no payload, or a reader that is bounded by the slice
            }

            ENSURE(required <= available, "index key exceeds its index node");
        }

        #endregion

        #region Write Extensions

        public static void Write(this BufferSlice buffer, bool value, int offset)
        {
            buffer.EnsureWritable();
            buffer.Array[buffer.Offset + offset] = value ? (byte)1 : (byte)0;
        }

        public static void Write(this BufferSlice buffer, byte value, int offset)
        {
            buffer.EnsureWritable();
            buffer.Array[buffer.Offset + offset] = value;
        }

        public static void Write(this BufferSlice buffer, Int16 value, int offset)
        {
            buffer.EnsureWritable();
            value.ToBytes(buffer.Array, buffer.Offset + offset);
        }

        public static void Write(this BufferSlice buffer, UInt16 value, int offset)
        {
            buffer.EnsureWritable();
            value.ToBytes(buffer.Array, buffer.Offset + offset);
        }

        public static void Write(this BufferSlice buffer, Int32 value, int offset)
        {
            buffer.EnsureWritable();
            value.ToBytes(buffer.Array, buffer.Offset + offset);
        }

        public static void Write(this BufferSlice buffer, UInt32 value, int offset)
        {
            buffer.EnsureWritable();
            value.ToBytes(buffer.Array, buffer.Offset + offset);
        }

        public static void Write(this BufferSlice buffer, float value, int offset)
        {
            buffer.EnsureWritable();
            BitConverter.GetBytes(value).CopyTo(buffer.Array, buffer.Offset + offset);
        }

        public static void Write(this BufferSlice buffer, Int64 value, int offset)
        {
            buffer.EnsureWritable();
            value.ToBytes(buffer.Array, buffer.Offset + offset);
        }

        public static void Write(this BufferSlice buffer, Double value, int offset)
        {
            buffer.EnsureWritable();
            value.ToBytes(buffer.Array, buffer.Offset + offset);
        }

        public static void Write(this BufferSlice buffer, Decimal value, int offset)
        {
            var bits = Decimal.GetBits(value);
            buffer.Write(bits[0], offset);
            buffer.Write(bits[1], offset + 4);
            buffer.Write(bits[2], offset + 8);
            buffer.Write(bits[3], offset + 12);
        }

        public static void Write(this BufferSlice buffer, DateTime value, int offset)
        {
            buffer.EnsureWritable();
            value.ToUniversalTime().Ticks.ToBytes(buffer.Array, buffer.Offset + offset);
        }

        public static void Write(this BufferSlice buffer, PageAddress value, int offset)
        {
            buffer.EnsureWritable();
            value.PageID.ToBytes(buffer.Array, buffer.Offset + offset);
            buffer[offset + 4] = value.Index;
        }

        public static void Write(this BufferSlice buffer, float[] value, int offset)
        {
            buffer.EnsureWritable();
            buffer.Write((ushort)value.Length, offset);
            offset += 2;
            foreach (var v in value)
            {
                BitConverter.GetBytes(v).CopyTo(buffer.Array, buffer.Offset + offset);
                offset += 4;
            }
        }

        public static void Write(this BufferSlice buffer, ObjectId value, int offset)
        {
            buffer.EnsureWritable();
            var span = new Span<byte>(buffer.Array, buffer.Offset + offset, 12);

            Write(span, value);
        }

        internal static void Write(Span<byte> destination, ObjectId value)
        {
            ENSURE(destination.Length >= 12, "span must contain at least 12 bytes");

            destination[0] = (byte)(value.Timestamp >> 24);
            destination[1] = (byte)(value.Timestamp >> 16);
            destination[2] = (byte)(value.Timestamp >> 8);
            destination[3] = (byte)(value.Timestamp);

            destination[4] = (byte)(value.Machine >> 16);
            destination[5] = (byte)(value.Machine >> 8);
            destination[6] = (byte)(value.Machine);

            destination[7] = (byte)(value.Pid >> 8);
            destination[8] = (byte)(value.Pid);

            destination[9] = (byte)(value.Increment >> 16);
            destination[10] = (byte)(value.Increment >> 8);
            destination[11] = (byte)(value.Increment);
        }

        public static void Write(this BufferSlice buffer, byte[] value, int offset)
        {
            buffer.EnsureWritable();
            Buffer.BlockCopy(value, 0, buffer.Array, buffer.Offset + offset, value.Length);
        }

        public static void Write(this BufferSlice buffer, string value, int offset)
        {
            buffer.EnsureWritable();
            Encoding.UTF8.GetBytes(value, 0, value.Length, buffer.Array, buffer.Offset + offset);
        }

        /// <summary>
        /// Wrtie any BsonValue. Use 1 byte for data type, 1 byte for length (optional), 0-255 bytes to value. 
        /// For document or array, use BufferWriter
        /// </summary>
        public static void WriteIndexKey(this BufferSlice buffer, BsonValue value, int offset)
        {
            DEBUG(IndexNode.GetKeyLength(value, true) <= MAX_INDEX_KEY_LENGTH, $"index key must have less than {MAX_INDEX_KEY_LENGTH} bytes");

            if (value.IsString)
            {
                var str = value.AsString;
                var strLength = (ushort)Encoding.UTF8.GetByteCount(str);

                ExtendedLengthHelper.WriteLength(BsonType.String, strLength, out var typeByte, out var lengthByte);

                buffer[offset++] = typeByte;
                buffer[offset++] = lengthByte;
                buffer.Write(str, offset);
            }
            else if(value.IsBinary)
            {
                var arr = value.AsBinary;

                ExtendedLengthHelper.WriteLength(BsonType.Binary, (ushort)arr.Length, out var typeByte, out var lengthByte);

                buffer[offset++] = typeByte;
                buffer[offset++] = lengthByte;
                buffer.Write(arr, offset);
            }
            else
            {
                buffer[offset++] = (byte)value.Type;

                switch (value.Type)
                {
                    case BsonType.Null:
                    case BsonType.MinValue:
                    case BsonType.MaxValue:
                        break;

                    case BsonType.Int32: buffer.Write(value.AsInt32, offset); break;
                    case BsonType.Int64: buffer.Write(value.AsInt64, offset); break;
                    case BsonType.Double: buffer.Write(value.AsDouble, offset); break;
                    case BsonType.Decimal: buffer.Write(value.AsDecimal, offset); break;

                    case BsonType.Document:
                        using (var w = new BufferWriter(buffer))
                        {
                            w.Skip(offset); // skip offset from buffer
                            w.WriteDocument(value.AsDocument, true);
                        }
                        break;
                    case BsonType.Array:
                        using (var w = new BufferWriter(buffer))
                        {
                            w.Skip(offset); // skip offset from buffer
                            w.WriteArray(value.AsArray, true);
                        }
                        break;

                    case BsonType.ObjectId: buffer.Write(value.AsObjectId, offset); break;
                    case BsonType.Guid: buffer.Write(value.AsGuid, offset); break;

                    case BsonType.Boolean: buffer[offset] = (value.AsBoolean) ? (byte)1 : (byte)0; break;
                    case BsonType.DateTime: buffer.Write(value.UtcInstant, offset); break;
                    case BsonType.Vector: buffer.Write(value.AsVector, offset); break;

                    default: throw new NotImplementedException();
                }
            }
        }

        #endregion
    }
}
