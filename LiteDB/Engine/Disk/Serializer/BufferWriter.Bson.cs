using System;

namespace LiteDB.Engine
{
    internal partial class BufferWriter
    {
        /// <summary>
        /// Write BsonArray as BSON specs. Returns array bytes count
        /// </summary>
        public int WriteArray(BsonArray value, bool recalc)
        {
            if (!NestingGuard.HasStack()) return this.WriteDeepContainer(value, recalc);

            var bytesCount = value.GetBytesCount(recalc);

            this.Write(bytesCount);

            for (var i = 0; i < value.Count; i++)
            {
                this.WriteElement(null, value[i], i);
            }

            this.Write((byte)0x00);

            return bytesCount;
        }

        /// <summary>
        /// Write BsonDocument as BSON specs. Returns document bytes count
        /// </summary>
        public int WriteDocument(BsonDocument value, bool recalc)
        {
            if (!NestingGuard.HasStack()) return this.WriteDeepContainer(value, recalc);

            var bytesCount = value.GetBytesCount(recalc);

            this.Write(bytesCount);

            foreach (var el in value.GetElements())
            {
                this.WriteElement(el.Key, el.Value);
            }

            this.Write((byte)0x00);

            return bytesCount;
        }

        private void WriteElement(string key, BsonValue value, int arrayIndex = -1)
        {
            // cast RawValue to avoid one if on As<Type>
            switch (value.Type)
            {
                case BsonType.Double:
                    this.Write((byte)0x01);
                    this.WriteElementKey(key, arrayIndex);
                    this.Write(value.AsDouble);
                    break;

                case BsonType.String:
                    this.Write((byte)0x02);
                    this.WriteElementKey(key, arrayIndex);
                    this.WriteString(value.AsString, true); // true = BSON Specs (add LENGTH at begin + \0 at end)
                    break;

                case BsonType.Document:
                    this.Write((byte)0x03);
                    this.WriteElementKey(key, arrayIndex);
                    this.WriteDocument(value.AsDocument, false);
                    break;

                case BsonType.Array:
                    this.Write((byte)0x04);
                    this.WriteElementKey(key, arrayIndex);
                    this.WriteArray(value.AsArray, false);
                    break;

                case BsonType.Binary:
                    this.Write((byte)0x05);
                    this.WriteElementKey(key, arrayIndex);
                    var bytes = value.AsBinary;
                    this.Write(bytes.Length);
                    this.Write((byte)0x00); // subtype 00 - Generic binary subtype
                    this.Write(bytes, 0, bytes.Length);
                    break;

                case BsonType.Guid:
                    this.Write((byte)0x05);
                    this.WriteElementKey(key, arrayIndex);
                    var guid = value.AsGuid;
                    this.Write(16);
                    this.Write((byte)0x04); // UUID
                    this.Write(guid);
                    break;

                case BsonType.ObjectId:
                    this.Write((byte)0x07);
                    this.WriteElementKey(key, arrayIndex);
                    this.Write(value.AsObjectId);
                    break;

                case BsonType.Boolean:
                    this.Write((byte)0x08);
                    this.WriteElementKey(key, arrayIndex);
                    this.Write((byte)(value.AsBoolean ? 0x01 : 0x00));
                    break;

                case BsonType.DateTime:
                    this.Write((byte)0x09);
                    this.WriteElementKey(key, arrayIndex);
                    var date = value.AsDateTime;
                    // do not convert to UTC min/max date values - #19
                    var utc = (date == DateTime.MinValue || date == DateTime.MaxValue) ? date : date.ToUniversalTime();
                    var ts = utc - BsonValue.UnixEpoch;
                    this.Write(Convert.ToInt64(ts.TotalMilliseconds));
                    break;

                case BsonType.Null:
                    this.Write((byte)0x0A);
                    this.WriteElementKey(key, arrayIndex);
                    break;

                case BsonType.Int32:
                    this.Write((byte)0x10);
                    this.WriteElementKey(key, arrayIndex);
                    this.Write(value.AsInt32);
                    break;

                case BsonType.Int64:
                    this.Write((byte)0x12);
                    this.WriteElementKey(key, arrayIndex);
                    this.Write(value.AsInt64);
                    break;

                case BsonType.Decimal:
                    this.Write((byte)0x13);
                    this.WriteElementKey(key, arrayIndex);
                    this.Write(value.AsDecimal);
                    break;

                case BsonType.MinValue:
                    this.Write((byte)0xFF);
                    this.WriteElementKey(key, arrayIndex);
                    break;

                case BsonType.MaxValue:
                    this.Write((byte)0x7F);
                    this.WriteElementKey(key, arrayIndex);
                    break;
                case BsonType.Vector:
                    this.Write((byte)0x64); // ✅ 0x64 = 100
                    this.WriteElementKey(key, arrayIndex);
                    this.Write(value.AsVector); // ✅ This should exist
                    break;
            }
        }

        /// <summary>
        /// Write a document or array where the stack runs low, with the same bytes as the recursive methods.
        /// </summary>
        private int WriteDeepContainer(BsonValue container, bool recalc)
        {
            var bytesCount = container.GetBytesCount(recalc);
            var walk = new ContainerWalk(container);

            this.Write(bytesCount);

            while (true)
            {
                if (!walk.Next(out var key, out var value))
                {
                    this.Write((byte)0x00);
                    if (!walk.Leave()) return bytesCount;
                }
                else if (value.IsDocument || value.IsArray)
                {
                    this.Write((byte)(value.IsDocument ? 0x03 : 0x04));
                    this.WriteElementKey(key, walk.ArrayIndex);
                    this.Write(value.GetBytesCount(false));
                    walk.Enter(value);
                }
                else
                {
                    this.WriteElement(key, value, walk.ArrayIndex);
                }
            }
        }
    }
}
