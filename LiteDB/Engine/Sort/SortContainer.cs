using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal class SortContainer : IDisposable
    {
        private readonly Collation _collation;
        private readonly int _size;
        private readonly int[] _orders;

        private int _remaining = 0;
        private int _count = 0;
        private bool _isEOF = false;

        private int _readPosition = 0;

        private BufferReader _reader = null;

        private readonly ArrayPool<byte> _bufferPool;

        /// <summary>
        /// Returns if current container has no more items to read
        /// </summary>
        public bool IsEOF => _isEOF;

        /// <summary>
        /// Get current/last read value in container
        /// </summary>
        public KeyValuePair<BsonValue, PageAddress> Current;

        /// <summary>
        /// Get container disk position
        /// </summary>
        public long Position { get; set; } = -1;

        /// <summary>
        /// Get how many keyValues this container contains
        /// </summary>
        public int Count => _count;

        public SortContainer(Collation collation, int size, IReadOnlyList<int> orders, ArrayPool<byte> bufferPool = null)
        {
            _bufferPool = bufferPool ?? ArrayPool<byte>.Shared;
            _collation = collation;
            _size = size;
            _orders = orders as int[] ?? orders.ToArray();
        }

        public void Insert(IEnumerable<KeyValuePair<BsonValue, PageAddress>> items, int order, BufferSlice buffer)
        {
            var query = order == Query.Ascending ?
                items.OrderBy(x => x.Key, _collation) : items.OrderByDescending(x => x.Key, _collation);

            var offset = 0;

            foreach(var item in query)
            {
                var keyLength = IndexNode.GetKeyLength(item.Key, false);

                if (keyLength > MAX_INDEX_KEY_LENGTH) throw LiteException.InvalidIndexKey($"Sort key must be less than {MAX_INDEX_KEY_LENGTH} bytes.");

                buffer.WriteIndexKey(item.Key, offset);

                offset += keyLength;

                buffer.Write(item.Value, offset);

                offset += PageAddress.SIZE;

                _remaining++;
            }

            _count = _remaining;
        }

        /// <summary>
        /// Initialize reader based on Stream (if data was persisted in disk) or Buffer (if all data fit in only 1 container)
        /// </summary>
        public void InitializeReader(Stream stream, BufferSlice buffer, bool utcDate)
        {
            if (stream != null)
            {
                _reader = new BufferReader(this.GetSourceFromStream(stream), utcDate);
            }
            else
            {
                _reader = new BufferReader(buffer, utcDate);
            }

            this.MoveNext();
        }

        public bool MoveNext()
        {
            if (_remaining == 0)
            {
                _isEOF = true;
                return false;
            }

            var key = _reader.ReadIndexKey();

            if (_orders.Length > 1)
            {
                key = SortKey.FromBsonValue(key, _orders);
            }
            var value = _reader.ReadPageAddress();

            this.Current = new KeyValuePair<BsonValue, PageAddress>(key, value);

            _remaining--;

            return true;
        }

        /// <summary>
        /// Get 8k buffer slices inside file container
        /// </summary>
        private IEnumerable<BufferSlice> GetSourceFromStream(Stream stream)
        {
            var bytes = _bufferPool.Rent(PAGE_SIZE);
            try
            {
                var buffer = new BufferSlice(bytes, 0, PAGE_SIZE);
                while (_readPosition < _size)
                {
                    ReadPage(stream, this.Position + _readPosition, bytes);

                    _readPosition += PAGE_SIZE;

                    yield return buffer;
                }
            }
            finally
            {
                _bufferPool.Return(bytes, true);
            }
        }

        private static void ReadPage(Stream stream, long position, byte[] bytes)
        {
            try
            {
                stream.Position = position;
                stream.Read(bytes, 0, PAGE_SIZE);
            }
            catch (IOException ex)
            {
                EngineState.MarkSortScratchFailure(ex);
                throw;
            }
        }

        public void Dispose()
        {
            _reader?.Dispose();
            _reader = null;
            this.Current = default;
        }
    }
}
