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
        // more than the definition of an index can have in v4
        private const int MAX_NAME_LENGTH = 612;

        // v4 writes other values behind the indexes
        private const int END = 4072;

        // unique, head, tail and free page of an index
        public const int INDEX_SIZE = 1 + 6 + 6 + 4;

        private readonly byte[] _buffer;

        public CollectionPageRepairV7(byte[] buffer)
        {
            _buffer = buffer;
        }

        /// <summary>
        /// Names of collections that v4 accepts
        /// </summary>
        public static bool IsValidName(string name) => name != null && Regex.IsMatch(name, @"^[\w-]{1,60}\z");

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

            for (var length = 0; length <= MAX_NAME_LENGTH; length++)
            {
                if (this.ReadIndexes(ref slot, ref position, length)) return this.Create(position, length, "index name");
            }

            return null;
        }

        /// <summary>
        /// The start of the page is damaged. Find the first index that is intact, with all indexes behind it. This can be the _id
        /// index or the one behind it. Returns the position of its name, or -1.
        /// </summary>
        public int FindIndexes(out int slot)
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

            return -1;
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
                IndexPageRepairV7.IsAddress(_buffer, unique + 1, long.MaxValue) && IndexPageRepairV7.IsAddress(_buffer, unique + 7, long.MaxValue);

            if (isRight == false) return false;

            var name = Encoding.UTF8.GetString(_buffer, position + 4, length);

            if (slot == 0 && name != "_id" && name.StartsWith("_id=", StringComparison.Ordinal) == false) return false;
            if (name.Any(char.IsControl)) return false;

            position = unique + INDEX_SIZE;

            return true;
        }
    }
}
