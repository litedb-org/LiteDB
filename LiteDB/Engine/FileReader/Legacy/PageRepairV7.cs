using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Repairs one damaged value in the frame of a v7 page: its type, its number of items, or the length of one item. Such a
    /// value moves everything behind it, so it would lose all items of the page. The strict rules of v4 for the rest of the
    /// page prove the right value: a repair counts only if the whole page follows them afterwards.
    /// </summary>
    internal sealed class PageRepairV7
    {
        private const int TYPE_POSITION = 4;
        private const int COUNT_POSITION = 13;
        private const int MAX_KEY_LENGTH = 512; // of v4
        private const int MAX_LEVELS = 32;
        private const int COLLECTION_INDEXES = 16;

        // v4 writes other values behind the indexes of a collection page
        private const int COLLECTION_END = 4072;

        private readonly byte[] _buffer;

        // position behind the last byte that is not zero
        private readonly int _end;

        // one change of the page: position, value and number of bytes
        private int _position = -1;
        private int _value;
        private int _size;

        public string Message { get; private set; }

        private PageRepairV7(byte[] buffer)
        {
            _buffer = buffer;
            _end = buffer.Length;

            while (_end > PageV7.PAGE_HEADER_SIZE && buffer[_end - 1] == 0) _end--;
        }

        /// <summary>
        /// Find the damaged value of a page. Returns null if the page is intact, or cannot be repaired.
        /// </summary>
        public static PageRepairV7 Find(byte[] buffer)
        {
            var repair = new PageRepairV7(buffer);
            var type = buffer[TYPE_POSITION];
            var count = BitConverter.ToUInt16(buffer, COUNT_POSITION);

            if (type == PageV7.TYPE_HEADER && BitConverter.ToUInt32(buffer, 0) == 0) return null;
            if (repair.IsIntact(type, count)) return null;

            // the type is right, and something else is wrong
            if (repair.TryItems(type, count)) return repair;

            foreach (var other in new[] { PageV7.TYPE_DATA, PageV7.TYPE_INDEX, PageV7.TYPE_COLLECTION, PageV7.TYPE_EXTEND })
            {
                if (other == type) continue;
                if (other == PageV7.TYPE_EXTEND && repair.CanBeExtend(type, count) == false) continue;
                if (other != PageV7.TYPE_EXTEND && (count == 0 || repair._end == PageV7.PAGE_HEADER_SIZE)) continue;
                if (repair.IsIntact(other, count) == false) continue;

                repair.Set(TYPE_POSITION, other, 1, $"its type is {type}, but its content is that of type {other}");
                return repair;
            }

            return null;
        }

        /// <summary>
        /// Write the repaired value into a copy of the page
        /// </summary>
        public void Apply(byte[] buffer)
        {
            for (var i = 0; i < _size; i++) buffer[_position + i] = (byte)(_value >> (8 * i));
        }

        private void Set(int position, int value, int size, string message)
        {
            _position = position;
            _value = value;
            _size = size;
            this.Message = message;
        }

        /// <summary>
        /// The bytes of a document follow no rule. A full page can only be an extend page, and pages of an unknown type must
        /// have zeros behind their content.
        /// </summary>
        private bool CanBeExtend(byte type, int count) =>
            count == PageV7.EXTEND_DATA_SIZE || (type != PageV7.TYPE_DATA && type != PageV7.TYPE_INDEX && type != PageV7.TYPE_COLLECTION && count > 0);

        private bool IsIntact(byte type, int count)
        {
            switch (type)
            {
                case 0: return count == 0 && _end == PageV7.PAGE_HEADER_SIZE;
                case PageV7.TYPE_COLLECTION: return this.ReadCollection(out _, out _);
                case PageV7.TYPE_INDEX: return this.ReadNodes(-1, null, out var nodes) && nodes.Count == count;
                case PageV7.TYPE_DATA: return this.ReadBlocks(-1, 0, 0, out var blocks) && blocks.Count == count;
                case PageV7.TYPE_EXTEND: return count > 0 && count <= PageV7.EXTEND_DATA_SIZE && _end <= PageV7.PAGE_HEADER_SIZE + count;
                default: return false;
            }
        }

        private bool TryItems(byte type, int count)
        {
            switch (type)
            {
                case PageV7.TYPE_COLLECTION: return this.TryCollection();
                case PageV7.TYPE_INDEX: return this.TryNodes(count);
                case PageV7.TYPE_DATA: return this.TryBlocks(count);
                default: return false;
            }
        }

        #region Data page

        private bool TryBlocks(int count)
        {
            if (this.ReadBlocks(-1, 0, 0, out var items)) return this.TryCount(count, items.Count);

            var position = items.Count == 0 ? PageV7.PAGE_HEADER_SIZE : items[items.Count - 1];

            if (position + 8 > _buffer.Length) return false;

            var length = BitConverter.ToUInt16(_buffer, position + 6);
            var isExtended = BitConverter.ToUInt32(_buffer, position + 2) != uint.MaxValue;
            var named = position + 12 <= _buffer.Length ? BitConverter.ToInt32(_buffer, position + 8) : 0;

            // a document in the page has no extend page
            if (isExtended && length > 0 && named == length && this.ReadBlocks(position, 2, -1, out items) && items.Count == count)
            {
                this.Set(position + 2, -1, 4, $"document {IndexOf(items, position)} of {count} is complete, but it names an extend page");
                return true;
            }

            var expected = isExtended ? 0 : named;

            if (expected < 0 || expected > ushort.MaxValue || expected == length) return false;
            if (this.ReadBlocks(position, 6, expected, out items) == false || items.Count != count) return false;

            this.Set(position + 6, expected, 2, $"the length of document {IndexOf(items, position)} of {count} is {length} instead of {expected}");
            return true;
        }

        /// <summary>
        /// Read data blocks up to the zeros behind the last one. The result is false if one breaks the rules, and it is then
        /// the last item.
        /// </summary>
        /// <param name="changed">Position of a block with another value</param>
        /// <param name="field">Offset of the value: 2 for the extend page, 6 for the length</param>
        private bool ReadBlocks(int changed, int field, int value, out List<int> items)
        {
            var position = PageV7.PAGE_HEADER_SIZE;
            var indexes = new HashSet<ushort>();

            items = new List<int>();

            while (position < _end)
            {
                items.Add(position);

                if (position + 8 > _buffer.Length || indexes.Add(BitConverter.ToUInt16(_buffer, position)) == false) return false;

                var extend = position == changed && field == 2 ? uint.MaxValue : BitConverter.ToUInt32(_buffer, position + 2);
                var length = position == changed && field == 6 ? value : BitConverter.ToUInt16(_buffer, position + 6);

                if (extend != uint.MaxValue)
                {
                    if (length != 0 || extend < 2) return false;
                }
                else if (length < 5 || position + 8 + length > _buffer.Length || BitConverter.ToInt32(_buffer, position + 8) != length)
                {
                    return false;
                }

                position += 8 + length;
            }

            return true;
        }

        #endregion

        #region Index page

        /// <summary>
        /// A changed value of one node
        /// </summary>
        private sealed class NodeChange
        {
            public int Position;
            public int Levels = -1;
            public int KeyLength = -1;
        }

        private bool TryNodes(int count)
        {
            if (this.ReadNodes(-1, null, out var items)) return this.TryCount(count, items.Count);

            // the damaged length is in the item that breaks the rules, or in the one before it
            foreach (var position in Enumerable.Reverse(items).Take(2))
            {
                if (position + 19 > _buffer.Length) continue;

                var length = BitConverter.ToUInt16(_buffer, position + 16);
                var fixedLength = GetKeyLength(_buffer[position + 18]);
                var lengths = fixedLength >= 0 ? Enumerable.Repeat(fixedLength, 1) : Enumerable.Range(0, MAX_KEY_LENGTH + 1);

                foreach (var other in lengths)
                {
                    if (other == length || this.ReadNodes(position, new NodeChange { KeyLength = other }, out var found) == false || found.Count != count) continue;

                    this.Set(position + 16, other, 2, $"the key length of entry {IndexOf(found, position)} of {count} is {length} instead of {other}");
                    return true;
                }

                for (var levels = 1; levels <= MAX_LEVELS; levels++)
                {
                    if (levels == _buffer[position + 2] || this.ReadNodes(position, new NodeChange { Levels = levels }, out var found) == false || found.Count != count) continue;

                    this.Set(position + 2, levels, 1, $"entry {IndexOf(found, position)} of {count} has {_buffer[position + 2]} levels instead of {levels}");
                    return true;
                }
            }

            return false;
        }

        private bool ReadNodes(int changed, NodeChange change, out List<int> items)
        {
            var position = PageV7.PAGE_HEADER_SIZE;
            var indexes = new HashSet<ushort>();

            items = new List<int>();

            while (position < _end)
            {
                items.Add(position);

                if (position + 19 > _buffer.Length || indexes.Add(BitConverter.ToUInt16(_buffer, position)) == false) return false;

                var levels = position == changed && change.Levels >= 0 ? change.Levels : _buffer[position + 2];
                var length = position == changed && change.KeyLength >= 0 ? change.KeyLength : BitConverter.ToUInt16(_buffer, position + 16);
                var type = _buffer[position + 18];

                if (levels < 1 || levels > MAX_LEVELS || _buffer[position + 3] >= COLLECTION_INDEXES) return false;
                if (type > (byte)BsonType.MaxValue || length > MAX_KEY_LENGTH) return false;

                var fixedLength = GetKeyLength(type);

                if (fixedLength >= 0 && fixedLength != length) return false;

                position += 19 + length;

                // the data block, and two links for each level
                for (var i = 0; i < 1 + levels * 2; i++, position += 6)
                {
                    if (position + 6 > _buffer.Length || this.IsAddress(position) == false) return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Number of bytes that every key of this type has, or -1
        /// </summary>
        private static int GetKeyLength(byte type)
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

        #endregion

        #region Collection page

        private bool TryCollection()
        {
            if (this.ReadCollection(out var position, out var previous)) return false;

            // the first index is always the _id, so its name tells where the name of the collection ends
            foreach (var start in this.FindIdNames())
            {
                if (this.TryLength(PageV7.PAGE_HEADER_SIZE, start - PageV7.PAGE_HEADER_SIZE - 20, "collection name")) return true;
            }

            foreach (var name in new[] { position, previous }.Where(x => x > 0))
            {
                for (var length = 0; length <= MAX_KEY_LENGTH + 100; length++)
                {
                    if (this.TryLength(name, length, "index name")) return true;
                }
            }

            return false;
        }

        private IEnumerable<int> FindIdNames()
        {
            for (var i = PageV7.PAGE_HEADER_SIZE + 21; i < PageV7.PAGE_HEADER_SIZE + 20 + 4 * 60 + 1 && i + 3 < _buffer.Length; i++)
            {
                if (_buffer[i] == '_' && _buffer[i + 1] == 'i' && _buffer[i + 2] == 'd') yield return i;
            }
        }

        private bool TryLength(int position, int length, string name)
        {
            var old = BitConverter.ToInt32(_buffer, position);

            if (length < 0 || length == old || this.ReadCollection(out _, out _, position, length) == false) return false;

            this.Set(position, length, 4, $"the length of its {name} is {old} instead of {length}");
            return true;
        }

        /// <summary>
        /// Read a collection page. If it breaks the rules, get the positions of the last two lengths of names.
        /// </summary>
        private bool ReadCollection(out int position, out int previous, int changed = -1, int value = 0)
        {
            position = PageV7.PAGE_HEADER_SIZE;
            previous = -1;

            if (this.TryReadText(position, changed, value, out var name, out var next) == false) return false;
            if (Regex.IsMatch(name, @"^[\w-]{1,60}\z") == false) return false;

            // skip DocumentCount and FreeDataPageID
            next += 8 + 4;

            for (var slot = 0; slot < COLLECTION_INDEXES; slot++)
            {
                previous = slot == 0 ? -1 : position;
                position = next;

                if (this.TryReadText(position, changed, value, out name, out next) == false || next + 17 > COLLECTION_END) return false;
                if (slot == 0 && name != "_id" && name.StartsWith("_id=", StringComparison.Ordinal) == false) return false;
                if (_buffer[next] > 1 || name.Any(char.IsControl)) return false;

                // v4 does not clear the end of a dropped index
                var isRight = name.Length == 0 ?
                    BitConverter.ToUInt32(_buffer, next + 1) == uint.MaxValue :
                    this.IsAddress(next + 1) && this.IsAddress(next + 7);

                if (isRight == false) return false;

                next += 1 + 6 + 6 + 4;
            }

            for (var i = next; i < COLLECTION_END; i++)
            {
                if (_buffer[i] != 0) return false;
            }

            return true;
        }

        private bool TryReadText(int position, int changed, int value, out string text, out int next)
        {
            text = null;
            next = 0;

            if (position + 4 > COLLECTION_END) return false;

            var length = position == changed ? value : BitConverter.ToInt32(_buffer, position);

            if (length < 0 || length > COLLECTION_END - position - 4) return false;

            text = Encoding.UTF8.GetString(_buffer, position + 4, length);
            next = position + 4 + length;
            return true;
        }

        #endregion

        private bool TryCount(int count, int found)
        {
            if (count == found || found == 0) return false;

            this.Set(COUNT_POSITION, found, 2, $"it has {found} items, but its header counts {count}");
            return true;
        }

        private bool IsAddress(int position)
        {
            var pageID = BitConverter.ToUInt32(_buffer, position);

            return pageID == uint.MaxValue ? BitConverter.ToUInt16(_buffer, position + 4) == ushort.MaxValue : pageID > 1;
        }

        private static int IndexOf(List<int> items, int position) => items.IndexOf(position) + 1;
    }
}
