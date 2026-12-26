using System;

namespace LiteDB.Engine
{
    internal sealed class IndexNodeV7
    {
        private readonly byte[] _buffer;
        private readonly int _keyPosition;
        private readonly ushort _keyLength;

        public IndexNodeV7(byte[] buffer, int keyPosition, ushort keyLength)
        {
            _buffer = buffer;
            _keyPosition = keyPosition;
            _keyLength = keyLength;
        }

        public AddressV7 Position { get; set; }

        /// <summary>
        /// Number of the index in its collection. The _id index has number 0.
        /// </summary>
        public byte Slot { get; set; }

        public AddressV7 DataBlock { get; set; }
        public AddressV7[] Prev { get; set; }
        public AddressV7[] Next { get; set; }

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

                // These name their own length. If it is wrong, the key would have the content of all entries behind it.
                if ((type == BsonType.Document || type == BsonType.Array) && BitConverter.ToInt32(_buffer, _keyPosition + 1) != _keyLength) return null;

                return new ByteReader(_buffer) { Position = _keyPosition }.ReadBsonValue(_keyLength);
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
