using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace LiteDB.Engine
{
    /// <summary>
    /// Finds a wrong length in front of a name on a collection page. The names are followed by values with strict rules, so only
    /// the right length makes the rest of the page valid.
    /// </summary>
    internal sealed class CollectionPageRepairV7
    {
        // v4 writes other values behind the indexes
        private const int END = 4072;

        // unique, head, tail and free page of an index
        public const int INDEX_SIZE = 1 + 6 + 6 + 4;

        private readonly byte[] _buffer;

        // position => position of the next control character
        private int[] _controls;

        public CollectionPageRepairV7(byte[] buffer)
        {
            _buffer = buffer;
        }

        /// <summary>
        /// Names of collections that v4 accepts
        /// </summary>
        public static bool IsValidName(string name) => name != null && Regex.IsMatch(name, @"^[\w-]{1,60}\z");

        /// <summary>
        /// The name and the first index follow the rules
        /// </summary>
        public bool HasStart() => this.ReadPage(-1, out var slot, out var position) || slot > 0 || (slot == 0 && this.ReadIndex(0, ref position, -1));

        public bool IsIntact() => this.ReadPage(-1, out _, out _);

        /// <summary>
        /// Check the list of indexes from a slot to its end
        /// </summary>
        public bool IsIntactFrom(int slot, int position) => this.ReadIndexes(ref slot, ref position, -1);

        public PageRepairV7 Find()
        {
            if (this.ReadPage(-1, out var slot, out var position)) return null;

            // the first index is always the _id, so its name tells where the name of the collection ends
            foreach (var start in this.FindIdNames())
            {
                // DocumentCount, FreeDataPageID and the length of the name are between them
                var length = start - PageV7.PAGE_HEADER_SIZE - 4 - 8 - 4 - 4;

                if (this.ReadPage(length, out _, out _)) return this.Create(PageV7.PAGE_HEADER_SIZE, length, "collection name");
            }

            if (slot < 0) return null;

            for (var length = 0; length <= END - position; length++)
            {
                if (this.ReadIndexes(ref slot, ref position, length)) return this.Create(position, length, "index name");
            }

            return null;
        }

        /// <summary>
        /// The start of the page is damaged. Find the first index that is intact, with all indexes behind it. This can be the _id
        /// index or the one behind it, and any other if nothing but the type tells that this is a collection page. Returns the
        /// position of its name, or -1.
        /// </summary>
        public int FindIndexes(out int slot, bool isCollection = false)
        {
            foreach (var start in this.FindIdNames())
            {
                slot = 0;

                if (this.IsIntactFrom(0, start - 4)) return start - 4;
            }

            // at any other position, the number of indexes is wrong
            var first = PageV7.PAGE_HEADER_SIZE + 4 + 1 + 8 + 4 + 4 + 3 + INDEX_SIZE;

            slot = 1;

            for (var position = first; position < first + 4 * 60; position++)
            {
                if (this.IsIntactFrom(1, position)) return position;
            }

            if (isCollection == false) return -1;

            var moved = this.FindMovedIndexes();

            if (moved < 0) return this.FindLastIndexes(out slot);

            slot = 0;
            return moved;
        }

        /// <summary>
        /// Find a complete list of indexes at any place. The values behind it can have moved as well, so they tell nothing.
        /// </summary>
        private int FindMovedIndexes()
        {
            for (var position = PageV7.PAGE_HEADER_SIZE; position < END; position++)
            {
                var next = position;
                var slot = 0;

                while (slot < PageV7.COLLECTION_INDEXES && this.ReadIndex(slot, ref next, -1)) slot++;

                if (slot == PageV7.COLLECTION_INDEXES) return position;
            }

            return -1;
        }

        /// <summary>
        /// Find the longest row of indexes that reaches the end of the list. The last slot has a fixed number, so their number tells
        /// the slot of the first one.
        /// </summary>
        private int FindLastIndexes(out int slot)
        {
            // position => number of slots from there to the end of the list plus 1
            var counts = new int[END + 1];
            var end = END;
            var result = -1;

            slot = PageV7.COLLECTION_INDEXES;

            while (end > PageV7.PAGE_HEADER_SIZE && _buffer[end - 1] == 0) end--;

            for (var position = END; position >= PageV7.PAGE_HEADER_SIZE; position--)
            {
                var next = position;

                if (position >= end) counts[position] = 1;
                else if (this.ReadIndex(1, ref next, -1) && counts[next] > 0) counts[position] = counts[next] + 1;

                // the _id index is always the first one
                if (counts[position] > 1 && this.IsIdName(position + 4, BitConverter.ToInt32(_buffer, position)))
                {
                    slot = 0;

                    // the list is complete, but at another place, or its end is lost, and nothing tells the slots
                    return counts[position] == PageV7.COLLECTION_INDEXES + 1 ? position : -1;
                }

                var first = PageV7.COLLECTION_INDEXES - counts[position] + 1;

                // a free slot tells nothing
                if (first < 2 || first >= slot || BitConverter.ToInt32(_buffer, position) == 0) continue;

                slot = first;
                result = position;
            }

            return result;
        }

        private PageRepairV7 Create(int position, int length, string name) =>
            new PageRepairV7(position, length, 4, $"the length of its {name} is {BitConverter.ToInt32(_buffer, position)} instead of {length}");

        private IEnumerable<int> FindIdNames()
        {
            var first = PageV7.PAGE_HEADER_SIZE + 4 + 1 + 8 + 4 + 4;

            // a name has up to 60 characters
            for (var i = first; i < first + 4 * 60; i++)
            {
                if (_buffer[i] == '_' && _buffer[i + 1] == 'i' && _buffer[i + 2] == 'd') yield return i;
            }
        }

        /// <summary>
        /// Read a collection page. If an index breaks the rules, get its slot and position.
        /// </summary>
        private bool ReadPage(int nameLength, out int slot, out int position)
        {
            slot = -1;
            position = PageV7.PAGE_HEADER_SIZE;

            var length = nameLength >= 0 ? nameLength : BitConverter.ToInt32(_buffer, position);

            if (length < 1 || length > 4 * 60) return false;
            if (IsValidName(Encoding.UTF8.GetString(_buffer, position + 4, length)) == false) return false;

            slot = 0;
            position += 4 + length + 8 + 4;

            return this.ReadIndexes(ref slot, ref position, -1);
        }

        /// <summary>
        /// Read the indexes from a slot to the end of the page. If one breaks the rules, and none has a changed length, get its
        /// slot and position.
        /// </summary>
        /// <param name="slot">Number of the first index</param>
        /// <param name="position">Its position in the page</param>
        /// <param name="changedLength">Another length for the name of the first index, or -1</param>
        private bool ReadIndexes(ref int slot, ref int position, int changedLength)
        {
            var next = position;

            for (var i = slot; i < PageV7.COLLECTION_INDEXES; i++)
            {
                var start = next;

                if (this.ReadIndex(i, ref next, i == slot ? changedLength : -1)) continue;

                if (changedLength < 0)
                {
                    slot = i;
                    position = start;
                }

                return false;
            }

            for (var i = next; i < END; i++)
            {
                if (_buffer[i] != 0) return false;
            }

            return true;
        }

        /// <summary>
        /// The name of the _id index, with or without an expression
        /// </summary>
        private bool IsIdName(int position, int length) =>
            length >= 3 && _buffer[position] == '_' && _buffer[position + 1] == 'i' && _buffer[position + 2] == 'd' && (length == 3 || _buffer[position + 3] == '=');

        /// <summary>
        /// Names are checked at each position of the page, and v4 has no limit for the length of a path, so do not read them each time
        /// </summary>
        private bool HasControl(int start, int end)
        {
            if (_controls == null)
            {
                var next = _buffer.Length;

                _controls = new int[_buffer.Length + 1];
                _controls[_buffer.Length] = next;

                for (var i = _buffer.Length - 1; i >= 0; i--)
                {
                    // U+0080 to U+009F have two bytes
                    if (_buffer[i] < 0x20 || _buffer[i] == 0x7f || (_buffer[i] == 0xc2 && i + 1 < _buffer.Length && _buffer[i + 1] >= 0x80 && _buffer[i + 1] < 0xa0)) next = i;

                    _controls[i] = next;
                }
            }

            return _controls[start] < end;
        }

        private bool ReadIndex(int slot, ref int position, int changedLength)
        {
            if (position + 4 > END) return false;

            var length = changedLength >= 0 ? changedLength : BitConverter.ToInt32(_buffer, position);

            if (length < 0 || length > END - position - 4 - INDEX_SIZE) return false;

            var unique = position + 4 + length;

            if (_buffer[unique] > 1) return false;

            // v4 does not clear the end of a dropped index
            var isRight = length == 0 ?
                BitConverter.ToUInt32(_buffer, unique + 1) == uint.MaxValue :
                AddressV7.IsValid(_buffer, unique + 1, long.MaxValue) && AddressV7.IsValid(_buffer, unique + 7, long.MaxValue);

            if (isRight == false) return false;

            if (slot == 0 && this.IsIdName(position + 4, length) == false) return false;
            if (this.HasControl(position + 4, unique)) return false;

            position = unique + INDEX_SIZE;

            return true;
        }
    }
}
