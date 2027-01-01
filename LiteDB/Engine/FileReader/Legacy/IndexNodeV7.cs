using System;

namespace LiteDB.Engine
{
    internal sealed class IndexNodeV7
    {
        private byte[] _buffer;
        private int _keyPosition;
        private readonly ushort _keyLength;

        public IndexNodeV7(byte[] buffer, int keyPosition, ushort keyLength)
        {
            _buffer = buffer;
            _keyPosition = keyPosition;
            _keyLength = keyLength;
        }

        public AddressV7 Position { get; set; }

        /// <summary>
        /// Keep only the key. The entries of a list can come from as many copies of their pages, and each would keep one in memory.
        /// </summary>
        public IndexNodeV7 Detach()
        {
            // the type is in front of the key, and a damaged length is no limit for a number, a Guid and the like
            var length = Math.Min(1 + Math.Max((int)_keyLength, 16), _buffer.Length - _keyPosition);

            if (length <= 0 || length == _buffer.Length) return this;

            var key = new byte[length];

            Buffer.BlockCopy(_buffer, _keyPosition, key, 0, length);

            _buffer = key;
            _keyPosition = 0;

            return this;
        }

        /// <summary>
        /// Number of the index in its collection. The _id index has number 0.
        /// </summary>
        public byte Slot { get; set; }

        public AddressV7 DataBlock { get; set; }

        /// <summary>
        /// The address in the file, if it is damaged and another one was found
        /// </summary>
        public AddressV7? DamagedLink { get; set; }

        public AddressV7[] Prev { get; set; }
        public AddressV7[] Next { get; set; }

        /// <summary>
        /// Position behind the entry in its page
        /// </summary>
        public int End { get; set; }

        /// <summary>
        /// The first and the last entry of an index have no document. If their address is damaged, their key and a missing link
        /// still tell.
        /// </summary>
        public bool HasDocument
        {
            get
            {
                if (this.DataBlock.IsEmpty) return false;
                if (this.DataBlock.PageID > 1 && this.Prev[0].IsEmpty == false && this.Next[0].IsEmpty == false) return true;

                var key = this.ReadKey();

                return key is null || (key.IsMinValue == false && key.IsMaxValue == false);
            }
        }

        /// <summary>
        /// Decode the key. Returns null if its bytes are damaged.
        /// </summary>
        public BsonValue ReadKey()
        {
            try
            {
                var type = (BsonType)_buffer[_keyPosition];

                if (type == BsonType.DateTime) return this.ReadDate();

                if (type == BsonType.Document || type == BsonType.Array) return ReadContainer(_buffer, _keyPosition, _keyLength, out var length) is BsonValue key && length == _keyLength ? key : null;

                return new ByteReader(_buffer) { Position = _keyPosition }.ReadBsonValue(_keyLength);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Read a document or an array up to where v4 stops: it reads whole elements until it is at or behind the end that the
        /// document names. Returns null if it does not end within the given number of bytes.
        /// </summary>
        public static BsonValue ReadContainer(byte[] buffer, int position, int maxLength, out int length)
        {
            length = 0;

            // the type is in front of the key. A wrong length may not give the key the content of all entries behind it.
            var bytes = new byte[Math.Min(1 + maxLength, buffer.Length - position)];

            Buffer.BlockCopy(buffer, position, bytes, 0, bytes.Length);

            try
            {
                var reader = new ByteReader(bytes);
                var key = reader.ReadBsonValue(0);

                length = reader.Position - 1;

                return length < 5 ? null : key;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// The index has the ticks of a date, and the document its milliseconds. v3 does not cut off the rest, so round
        /// it as v3 does when it writes the document.
        /// </summary>
        private BsonValue ReadDate()
        {
            var ticks = BitConverter.ToInt64(_buffer, _keyPosition + 1);
            var milliseconds = Convert.ToInt64((new DateTime(ticks, DateTimeKind.Utc) - BsonValue.UnixEpoch).TotalMilliseconds);
            var last = (DateTime.MaxValue.Ticks - BsonValue.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond;

            // the maximum is a value of its own, also in the document
            return milliseconds > last ? DateTime.MaxValue : BsonValue.UnixEpoch.AddMilliseconds(milliseconds);
        }

        /// <summary>
        /// Number of bytes that every key of this type has, or -1
        /// </summary>
        public static int GetKeyLength(byte type)
        {
            switch ((BsonType)type)
            {
                case BsonType.MinValue:
                case BsonType.Null:
                case BsonType.MaxValue: return 0;
                case BsonType.Boolean: return 1;
                case BsonType.Int32: return 4;
                case BsonType.Int64:
                case BsonType.Double:
                case BsonType.DateTime: return 8;
                case BsonType.ObjectId: return 12;
                case BsonType.Decimal:
                case BsonType.Guid: return 16;
                default: return -1;
            }
        }
    }

    internal sealed class DataBlockV7
    {
        /// <summary>
        /// Address for index entries
        /// </summary>
        public AddressV7 Position { get; set; }

        /// <summary>
        /// Number of the block in its page. Unlike the index in the address, no damage can give it to two blocks.
        /// </summary>
        public AddressV7 Place { get; set; }

        /// <summary>
        /// First extend page of a document that does not fit into a data page
        /// </summary>
        public uint ExtendPageID { get; set; }

        public bool IsExtended => this.ExtendPageID != uint.MaxValue;
        public byte[] Data { get; set; }
    }
}
