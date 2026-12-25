using System;
using System.Buffers;
using System.Collections.Generic;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Write data types/BSON data into byte[]. It's forward only and support multi buffer slice as source
    /// </summary>
    internal partial class BufferWriter : IDisposable
    {
        private IEnumerator<BufferSlice> _source;

        private BufferSlice _current;
        private int _currentPosition = 0; // position in _current
        private int _position = 0; // global position

        private bool _isEOF = false;

        private readonly ArrayPool<byte> _bufferPool = ArrayPool<byte>.Shared;

        /// <summary>
        /// Current global cursor position
        /// </summary>
        public int Position => _position;

        /// <summary>
        /// Indicate position are at end of last source array segment
        /// </summary>
        public bool IsEOF => _isEOF;

        public BufferWriter(byte[] buffer)
            : this(new BufferSlice(buffer, 0, buffer.Length))
        {
        }

        public BufferWriter(BufferSlice buffer)
        {
            _source = null;

            _current = buffer;
        }

        public BufferWriter(IEnumerable<BufferSlice> source, ArrayPool<byte> bufferPool = null)
        {
            _bufferPool = bufferPool ?? ArrayPool<byte>.Shared;
            _source = source.GetEnumerator();

            try
            {
                _source.MoveNext();
                _current = _source.Current;
            }
            catch
            {
                _source.Dispose();
                throw;
            }
        }

        #region Basic Write

        /// <summary>
        /// Move forward in current segment. If array segment finish, open next segment
        /// Returns true if move to another segment - returns false if continue in same segment
        /// </summary>
        private bool MoveForward(int count)
        {
            // do not move forward if source finish
            if (_isEOF) return false;

            ENSURE(_currentPosition + count <= _current.Count, "forward is only for current segment");

            _currentPosition += count;
            _position += count;

            // request new source array if _current all consumed
            if (_currentPosition == _current.Count)
            {
                if (_source == null || _source.MoveNext() == false)
                {
                    _isEOF = true;
                }
                else
                {
                    _current = _source.Current;
                    _currentPosition = 0;
                }

                return true;
            }

            return false;
        }

        /// <summary>
        /// Write bytes from buffer into segmentsr. Return how many bytes was write
        /// </summary>
        public int Write(byte[] buffer, int offset, int count)
        {
            var bufferPosition = 0;

            while (bufferPosition < count)
            {
                var bytesLeft = _current.Count - _currentPosition;
                var bytesToCopy = Math.Min(count - bufferPosition, bytesLeft);

                // fill buffer
                if (buffer != null)
                {
                    Buffer.BlockCopy(buffer,
                        offset + bufferPosition,
                        _current.Array,
                        _current.Offset + _currentPosition,
                        bytesToCopy);
                }

                bufferPosition += bytesToCopy;

                // move position in current segment (and go to next segment if finish)
                this.MoveForward(bytesToCopy);

                if (_isEOF) break;
            }

            ENSURE(count == bufferPosition, "current value must fit inside defined buffer");

            return bufferPosition;
        }

        /// <summary>
        /// Write bytes from buffer into segmentsr. Return how many bytes was write
        /// </summary>
        public int Write(byte[] buffer) => this.Write(buffer, 0, buffer.Length);

        /// <summary>
        /// Skip bytes (same as Write but with no array copy)
        /// </summary>
        public int Skip(int count) => this.Write(null, 0, count);

        /// <summary>
        /// Consume all data source until finish
        /// </summary>
        public void Consume()
        {
            if (_source != null)
            {
                while (_source.MoveNext())
                {
                }
            }
        }

        #endregion
        
        #region String
        
        /// <summary>
        /// Write String with \0 at end
        /// </summary>
        public partial void WriteCString(string value);
        
        /// <summary>
        /// Write string into output buffer.
        /// Support direct string (with no length information) or BSON specs: with (legnth + 1) [4 bytes] before and '\0' at end = 5 extra bytes
        /// </summary>
        public partial void WriteString(string value, bool specs);
        
        #endregion

        #region Numbers

        private void WriteNumber<T>(T value, Action<T, byte[], int> toBytes, int size)
        {
            if (_currentPosition + size <= _current.Count)
            {
                toBytes(value, _current.Array, _current.Offset + _currentPosition);

                this.MoveForward(size);
            }
            else
            {
                var buffer = _bufferPool.Rent(size);
                try
                {
                    toBytes(value, buffer, 0);

                    this.Write(buffer, 0, size);
                }
                finally
                {
                    _bufferPool.Return(buffer, true);
                }
            }
        }

        public void Write(Int32 value) => this.WriteNumber(value, BufferExtensions.ToBytes, 4);
        public void Write(Int64 value) => this.WriteNumber(value, BufferExtensions.ToBytes, 8);
        public void Write(UInt16 value) => this.WriteNumber(value, BufferExtensions.ToBytes, 2);
        public void Write(UInt32 value) => this.WriteNumber(value, BufferExtensions.ToBytes, 4);
        public void Write(Single value) => this.WriteNumber(value, BufferExtensions.ToBytes, 4);
        public void Write(Double value) => this.WriteNumber(value, BufferExtensions.ToBytes, 8);

        public void Write(Decimal value)
        {
            var bits = Decimal.GetBits(value);
            this.Write(bits[0]);
            this.Write(bits[1]);
            this.Write(bits[2]);
            this.Write(bits[3]);
        }

        #endregion

        #region Complex Types

        /// <summary>
        /// Write DateTime as UTC ticks (not BSON format)
        /// </summary>
        public void Write(DateTime value)
        {
            var utc = (value == DateTime.MinValue || value == DateTime.MaxValue) ? value : value.ToUniversalTime();

            this.Write(utc.Ticks);
        }

        /// <summary>
        /// Write Guid as 16 bytes array
        /// </summary>
        public void Write(Guid value)
        {
            if (_currentPosition + 16 <= _current.Count)
            {
                _current.EnsureWritable();
                var span = new Span<byte>(_current.Array, _current.Offset + _currentPosition, 16);

                BufferSliceExtensions.Write(span, value);

                this.MoveForward(16);
            }
            else
            {
                Span<byte> buffer = stackalloc byte[16];

                BufferSliceExtensions.Write(buffer, value);

                this.Write(buffer);
            }
        }

        /// <summary>
        /// Write ObjectId as 12 bytes array
        /// </summary>
        public void Write(ObjectId value)
        {
            if (_currentPosition + 12 <= _current.Count)
            {
                _current.EnsureWritable();
                var span = new Span<byte>(_current.Array, _current.Offset + _currentPosition, 12);

                BufferSliceExtensions.Write(span, value);

                this.MoveForward(12);
            }
            else
            {
                Span<byte> buffer = stackalloc byte[12];

                BufferSliceExtensions.Write(buffer, value);

                this.Write(buffer);
            }
        }

        /// <summary>
        /// Write a boolean as 1 byte (0 or 1)
        /// </summary>
        public void Write(bool value)
        {
            _current[_currentPosition] = value ? (byte)0x01 : (byte)0x00;
            this.MoveForward(1);
        }

        /// <summary>
        /// Write single byte
        /// </summary>
        public void Write(byte value)
        {
            _current[_currentPosition] = value;
            this.MoveForward(1);
        }

        /// <summary>
        /// Write PageAddress as PageID, Index
        /// </summary>
        internal void Write(PageAddress address)
        {
            this.Write(address.PageID);
            this.Write(address.Index);
        }

        /// <summary>
        /// A vector is stored with a two-byte length. A longer one is invalid input, not a damaged data file.
        /// </summary>
        internal static void RequireVectorLength(float[] vector)
        {
            if (vector.Length > ushort.MaxValue) throw LiteException.VectorTooLong(vector.Length);
        }

        public void Write(float[] vector)
        {
            RequireVectorLength(vector);

            this.Write((ushort)vector.Length);

            for (var i = 0; i < vector.Length; i++)
            {
                this.Write(vector[i]);
            }
        }

        #endregion

        #region BsonDocument as SPECS

        /// <summary>
        /// Write BsonArray as BSON specs. Returns array bytes count
        /// </summary>
        public int WriteArray(BsonArray value, bool recalc)
        {
            var lowStack = NestingGuard.Enter();
            try
            {
                var bytesCount = value.GetBytesCount(recalc);

                this.Write(bytesCount);

                for (var i = 0; i < value.Count; i++)
                {
                    this.WriteElement(null, value[i], i);
                }

                this.Write((byte)0x00);

                return bytesCount;
            }
            finally
            {
                if (lowStack) NestingGuard.Exit();
            }
        }

        /// <summary>
        /// Write BsonDocument as BSON specs. Returns document bytes count
        /// </summary>
        public int WriteDocument(BsonDocument value, bool recalc)
        {
            var lowStack = NestingGuard.Enter();
            try
            {
                var bytesCount = value.GetBytesCount(recalc);

                this.Write(bytesCount);

                foreach (var el in value.GetElements())
                {
                    this.WriteElement(el.Key, el.Value);
                }

                this.Write((byte)0x00);

                return bytesCount;
            }
            finally
            {
                if (lowStack) NestingGuard.Exit();
            }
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

        #endregion

        public void Dispose()
        {
            var source = _source;
            _source = null;
            _current = null;
            source?.Dispose();
        }
    }
}
