using System;
using System.Collections.Generic;
using System.Linq;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Repair of one damaged value in the frame of a v7 page: its type, its number of items, the length or the extend link of a
    /// document, or the key length or the levels of an index entry. Such a value moves everything behind it, or hides it. The
    /// strict rules of v4 for the rest of the page prove the right value: a repair counts only if the whole page follows them
    /// afterwards, and no other value explains the page as well.
    /// </summary>
    internal sealed class PageRepairV7
    {
        private const int TYPE_POSITION = 4;
        private const int COUNT_POSITION = 13;

        // types of fields in a document that can have a small number, or the length of an empty value, and zeros
        private const byte BSON_DOCUMENT = 0x03;
        private const byte BSON_ARRAY = 0x04;
        private const byte BSON_BINARY = 0x05;
        private const byte BSON_DATE = 0x09;
        private const byte BSON_INT32 = 0x10;
        private const byte BSON_INT64 = 0x12;
        private const byte BSON_DECIMAL = 0x13;

        // a block has at least 8 bytes
        private const int MAX_BLOCKS = PageV7.EXTEND_DATA_SIZE / 8;

        // v4 searches a free index for a new block from the number of blocks upwards
        private const int MAX_BLOCK_INDEX = 2 * MAX_BLOCKS;

        // an index entry with an empty key and one level
        private const int MAX_NODES = PageV7.EXTEND_DATA_SIZE / 37;

        private readonly int _position;
        private readonly long _value;
        private readonly int _size;

        public string Message { get; }

        /// <summary>
        /// The page counts more items than it has, and nothing tells if the count is wrong or if items are lost. Then this is the
        /// number of items that can be read, and otherwise -1.
        /// </summary>
        public int Items { get; private set; } = -1;

        // number of items if the header is lost
        private ushort _count;

        /// <summary>
        /// The whole page header is lost
        /// </summary>
        public bool IsStart => _position == 0;

        public PageRepairV7(int position, long value, int size, string message)
        {
            _position = position;
            _value = value;
            _size = size;
            this.Message = message;
        }

        public static PageRepairV7 Count(int found, int count, bool isCertain)
        {
            if (isCertain) return new PageRepairV7(COUNT_POSITION, found, 2, $"it has {found} items, but its header counts {count}");

            return new PageRepairV7(COUNT_POSITION, count, 2, "only zeros follow") { Items = found };
        }

        public static PageRepairV7 Type(byte type, byte expected) =>
            new PageRepairV7(TYPE_POSITION, expected, 1, $"its type is {type}, but its content is that of type {expected}");

        private static PageRepairV7 Start(uint pageID, byte type, int count = 1, int items = -1) =>
            new PageRepairV7(0, pageID | ((long)type << 32), 5, "its start is lost") { _count = (ushort)(items < 0 ? count : 0), Items = items };

        /// <summary>
        /// Write the repaired value into a copy of the page
        /// </summary>
        public void Apply(byte[] buffer)
        {
            // the page id is in front of all others, so nothing in the header is right
            if (this.IsStart) Array.Clear(buffer, 0, PageV7.PAGE_HEADER_SIZE);

            for (var i = 0; i < _size; i++) buffer[_position + i] = (byte)(_value >> (8 * i));

            if (this.IsStart) BitConverter.GetBytes(_count).CopyTo(buffer, COUNT_POSITION);
        }

        /// <summary>
        /// Find the damaged value of a page. Returns null if the page is intact, or cannot be repaired.
        /// </summary>
        /// <param name="buffer">Content of the page</param>
        /// <param name="pages">Number of pages in the file</param>
        public static PageRepairV7 Find(byte[] buffer, long pages)
        {
            var type = buffer[TYPE_POSITION];
            var count = BitConverter.ToUInt16(buffer, COUNT_POSITION);
            var end = GetEnd(buffer);

            if (type == PageV7.TYPE_HEADER && BitConverter.ToUInt32(buffer, 0) == 0) return null;
            if (IsIntact(buffer, type, count, end, pages)) return null;

            // the type is right, and something else is wrong
            var repair =
                type == PageV7.TYPE_COLLECTION ? new CollectionPageRepairV7(buffer).Find() :
                type == PageV7.TYPE_INDEX ? new IndexPageRepairV7(buffer, end, pages).Find(count) :
                type == PageV7.TYPE_DATA ? FindInBlocks(buffer, count, end) : null;

            if (repair != null) return repair;

            foreach (var other in new[] { PageV7.TYPE_DATA, PageV7.TYPE_INDEX, PageV7.TYPE_COLLECTION, PageV7.TYPE_EXTEND })
            {
                if (other == type) continue;
                if (other == PageV7.TYPE_EXTEND && CanBeExtend(type, count) == false) continue;
                if (other != PageV7.TYPE_EXTEND && (count == 0 || end == PageV7.PAGE_HEADER_SIZE)) continue;
                if (IsIntact(buffer, other, count, end, pages) == false) continue;

                return Type(type, other);
            }

            return null;
        }

        /// <summary>
        /// Find a page whose start is lost: neither the type nor the page id is right, but its content is that of a collection or an
        /// index, or blocks reach its end
        /// </summary>
        public static PageRepairV7 FindStart(byte[] buffer, uint pageID, long pages, bool isCollection, Lazy<PageRepairV7> repair, Func<uint, bool> isExtendStart, Func<uint, byte[]> read)
        {
            var type = buffer[TYPE_POSITION];

            // in a small file, a number that lost only its last bytes is still right
            var isLost = type == 0 && BitConverter.ToUInt16(buffer, COUNT_POSITION) == 0;

            // The damage can start behind the number. No page but the first has such a type, and nothing else tells the right one.
            var isTypeLost = (type < PageV7.TYPE_COLLECTION || type > PageV7.TYPE_EXTEND) && IsIntact(buffer, pages) == false && repair.Value == null;

            if (BitConverter.ToUInt32(buffer, 0) == pageID && isLost == false && isTypeLost == false) return FindOther(buffer, pageID, pages, isCollection, repair, isExtendStart, read);

            // the type can be any number, and the list of indexes follows strict rules
            if (type != PageV7.TYPE_COLLECTION && IsCollection(buffer, false)) return Start(pageID, PageV7.TYPE_COLLECTION);
            if (type > 0 && type <= PageV7.TYPE_EXTEND && IsIntact(buffer, pages)) return null;
            if (type != PageV7.TYPE_COLLECTION && isCollection && IsCollection(buffer, true)) return Start(pageID, PageV7.TYPE_COLLECTION);

            // the last link of an index page can look like a block, so this comes first
            var index = new IndexPageRepairV7(buffer, GetEnd(buffer), pages, pageID, read);
            var count = index.CountWithoutHeader();

            if (count > 0) return Start(pageID, PageV7.TYPE_INDEX, count);
            if (index.FindLast(out _) > 0) return Start(pageID, PageV7.TYPE_INDEX, items: 0);

            // only the type is lost, and there is another damage behind the first documents
            if (isTypeLost && isLost == false && BitConverter.ToUInt32(buffer, 0) == pageID && ReadBlocks(buffer, GetEnd(buffer), -1, 0, 0, out var items) == false && items.Count > 2) return Type(type, PageV7.TYPE_DATA);

            if (type != PageV7.TYPE_DATA && FindLastBlocks(buffer, isExtendStart).Count > 0) return Start(pageID, PageV7.TYPE_DATA, items: 0);

            return null;
        }

        /// <summary>
        /// The page has the list of indexes of a collection, or its end if the header names this page
        /// </summary>
        private static bool IsCollection(byte[] buffer, bool isNamed) =>
            new CollectionPageRepairV7(buffer).FindIndexes(out var slot, isNamed) >= 0 && slot < PageV7.COLLECTION_INDEXES - 2;

        /// <summary>
        /// By chance, a damaged type can be that of another kind of page. The own one must not match: then the page still has the items
        /// in front of the damage.
        /// </summary>
        private static PageRepairV7 FindOther(byte[] buffer, uint pageID, long pages, bool isCollection, Lazy<PageRepairV7> repair, Func<uint, bool> isExtendStart, Func<uint, byte[]> read)
        {
            var type = buffer[TYPE_POSITION];

            // the bytes of an extend page follow no rule, so its type alone proves nothing
            if (isCollection && type == PageV7.TYPE_EXTEND && repair.Value == null && IsCollection(buffer, false)) return Start(pageID, PageV7.TYPE_COLLECTION);
            if (type > PageV7.TYPE_DATA || IsIntact(buffer, pages) || repair.Value != null) return null;
            if (type == PageV7.TYPE_COLLECTION && new CollectionPageRepairV7(buffer).HasStart()) return null;
            if (type == PageV7.TYPE_INDEX && new IndexPageRepairV7(buffer, GetEnd(buffer), pages, pageID).HasStart()) return null;
            if (type != PageV7.TYPE_COLLECTION && IsCollection(buffer, isCollection)) return Start(pageID, PageV7.TYPE_COLLECTION);

            if (type != PageV7.TYPE_INDEX)
            {
                var index = new IndexPageRepairV7(buffer, GetEnd(buffer), pages, pageID, read);
                var count = index.CountWithoutHeader();

                if (count > 0) return Start(pageID, PageV7.TYPE_INDEX, count);
                if (index.FindLast(out _) > 0) return Start(pageID, PageV7.TYPE_INDEX, items: 0);
            }

            // the last bytes of an index entry can look like a block
            return type != PageV7.TYPE_DATA && FindLastBlocks(buffer, isExtendStart).Count > 2 ? Start(pageID, PageV7.TYPE_DATA, items: 0) : null;
        }

        /// <summary>
        /// The page follows all rules of v4
        /// </summary>
        public static bool IsIntact(byte[] buffer, long pages) =>
            IsIntact(buffer, buffer[TYPE_POSITION], BitConverter.ToUInt16(buffer, COUNT_POSITION), GetEnd(buffer), pages);

        /// <summary>
        /// Position behind the last byte that is not zero
        /// </summary>
        public static int GetEnd(byte[] buffer)
        {
            var end = buffer.Length;

            while (end > PageV7.PAGE_HEADER_SIZE && buffer[end - 1] == 0) end--;

            return end;
        }

        /// <summary>
        /// The bytes of a document follow no rule. So the page must count more items than one of its type can have.
        /// </summary>
        private static bool CanBeExtend(byte type, int count) => count > (
            type == PageV7.TYPE_DATA ? MAX_BLOCKS :
            type == PageV7.TYPE_INDEX ? MAX_NODES :
            type == PageV7.TYPE_COLLECTION ? 1 : 0);

        private static bool IsIntact(byte[] buffer, byte type, int count, int end, long pages)
        {
            switch (type)
            {
                case 0: return count == 0 && end == PageV7.PAGE_HEADER_SIZE;
                case PageV7.TYPE_COLLECTION: return new CollectionPageRepairV7(buffer).IsIntact();
                case PageV7.TYPE_INDEX: return new IndexPageRepairV7(buffer, end, pages).IsIntact(count);
                case PageV7.TYPE_DATA: return ReadBlocks(buffer, end, -1, 0, 0, out var blocks) && blocks.Count == count;
                case PageV7.TYPE_EXTEND: return count > 0 && count <= PageV7.EXTEND_DATA_SIZE && end <= PageV7.PAGE_HEADER_SIZE + count;
                default: return false;
            }
        }

        private static PageRepairV7 FindInBlocks(byte[] buffer, int count, int end)
        {
            if (ReadBlocks(buffer, end, -1, 0, 0, out var items))
            {
                return items.Count == 0 ? null : Count(items.Count, count, items.Count > count);
            }

            var position = items[items.Count - 1];

            if (position + 8 > buffer.Length) return null;

            var length = BitConverter.ToUInt16(buffer, position + 6);
            var isExtended = BitConverter.ToUInt32(buffer, position + 2) != uint.MaxValue;
            var named = position + 12 <= buffer.Length ? BitConverter.ToInt32(buffer, position + 8) : 0;

            // a document in the page has no extend page
            if (isExtended && length > 0 && named == length && ReadBlocks(buffer, end, position, 2, -1, out items) && items.Count == count)
            {
                return new PageRepairV7(position + 2, -1, 4, $"document {items.IndexOf(position) + 1} of {count} is complete, but it names an extend page");
            }

            var expected = isExtended ? 0 : named;

            if (expected == length) return null;

            var number = items.Count;
            var isBlockWrong = expected >= 0 && expected <= ushort.MaxValue && ReadBlocks(buffer, end, position, 6, expected, out items) && items.Count == count;

            // the document has its length as well, and that one can be damaged
            if (isExtended == false && position + 8 + length <= buffer.Length && position + 12 <= buffer.Length)
            {
                var copy = (byte[])buffer.Clone();
                var repair = new PageRepairV7(position + 8, length, 4, $"document {number} of {count} names {named} instead of {length} bytes as its length");

                repair.Apply(copy);

                if (ReadBlocks(copy, end, -1, 0, 0, out items) && items.Count == count)
                {
                    // behind the last document of a page are zeros, so both lengths can fit
                    if (isBlockWrong == false || DataReaderV7.IsDocument(copy.Skip(position + 8).Take(length).ToArray())) return repair;
                }
            }

            if (isBlockWrong == false) return null;

            return new PageRepairV7(position + 6, expected, 2, $"the length of document {number} of {count} is {length} instead of {expected}");
        }

        /// <summary>
        /// Read data blocks up to the zeros behind the last one. The result is false if one breaks the rules, and it is then
        /// the last item.
        /// </summary>
        /// <param name="buffer">Content of the page</param>
        /// <param name="end">Position behind the last byte that is not zero</param>
        /// <param name="changed">Position of a block with another value</param>
        /// <param name="field">Offset of the value: 2 for the extend page, 6 for the length</param>
        /// <param name="value">The other value</param>
        /// <param name="items">Positions of the blocks</param>
        private static bool ReadBlocks(byte[] buffer, int end, int changed, int field, int value, out List<int> items)
        {
            var position = PageV7.PAGE_HEADER_SIZE;
            var indexes = new HashSet<ushort>();

            items = new List<int>();

            while (position < end)
            {
                items.Add(position);

                if (position + 8 > buffer.Length || indexes.Add(BitConverter.ToUInt16(buffer, position)) == false) return false;

                position = GetNextBlock(buffer, position, changed, field, value);

                if (position < 0) return false;
            }

            return true;
        }

        /// <summary>
        /// Get the position behind a block, or -1 if it breaks a rule
        /// </summary>
        private static int GetNextBlock(byte[] buffer, int position, int changed, int field, int value)
        {
            if (position + 8 > buffer.Length) return -1;

            var extend = position == changed && field == 2 ? uint.MaxValue : BitConverter.ToUInt32(buffer, position + 2);
            var length = position == changed && field == 6 ? value : BitConverter.ToUInt16(buffer, position + 6);

            if (extend != uint.MaxValue) return length == 0 && extend > 1 ? position + 8 : -1;
            if (length < 5 || position + 8 + length > buffer.Length || BitConverter.ToInt32(buffer, position + 8) != length) return -1;

            return position + 8 + length;
        }

        /// <summary>
        /// The last character of the name of a field, the zero behind it and a small number look like a block that names an extend
        /// page. An Int32 needs two more zeros: the ends of the documents around it. In front of a real block is the end of another one.
        /// </summary>
        private static bool IsNumber(byte[] buffer, int position)
        {
            if (buffer[position] < ' ' || buffer[position + 1] != 0) return false;

            while (position > PageV7.PAGE_HEADER_SIZE && buffer[position] >= ' ') position--;

            return buffer[position] is BSON_DOCUMENT or BSON_ARRAY or BSON_BINARY or BSON_DATE or BSON_INT32 or BSON_INT64 or BSON_DECIMAL;
        }

        private static bool IsExtendBlock(byte[] buffer, int position, Func<uint, bool> isExtendStart) =>
            GetNextBlock(buffer, position, -1, 0, 0) == position + 8 &&
            BitConverter.ToUInt16(buffer, position) <= MAX_BLOCK_INDEX &&
            BitConverter.ToUInt32(buffer, position + 2) != uint.MaxValue &&
            IsNumber(buffer, position) == false &&
            isExtendStart(BitConverter.ToUInt32(buffer, position + 2));

        /// <summary>
        /// Find the blocks behind a damaged part of a data page: the longest row of blocks that follows the rules up to the end of
        /// the content. Returns their positions.
        /// </summary>
        /// <param name="buffer">Content of the page</param>
        /// <param name="isExtendStart">Tells if a document starts at an extend page. The last bytes of a document can look like a
        /// block that names one.</param>
        public static List<int> FindLastBlocks(byte[] buffer, Func<uint, bool> isExtendStart)
        {
            var result = new List<int>();
            var end = GetEnd(buffer);

            if (ReadBlocks(buffer, end, -1, 0, 0, out var items)) return buffer[4] != PageV7.TYPE_DATA || BitConverter.ToUInt16(buffer, COUNT_POSITION) == 0 ? items : result;

            // position => position behind this block, if the blocks from there reach the end
            var next = new int[buffer.Length + 1];
            var counts = new int[buffer.Length + 1];
            var first = -1;

            // without the page header, the first block can be the damaged one, and have the index of another one
            var isStartLost = buffer[TYPE_POSITION] != PageV7.TYPE_DATA || BitConverter.ToUInt16(buffer, COUNT_POSITION) == 0;
            // blocks that were written over a part of the page can hide an intact one
            var start = isStartLost ? items[0] - 1 : items[0];

            for (var position = end - 1; position > start; position--)
            {
                var behind = GetNextBlock(buffer, position, -1, 0, 0);

                if (behind < 0 || (behind < end && next[behind] == 0)) continue;
                if (BitConverter.ToUInt16(buffer, position) > MAX_BLOCK_INDEX) continue;

                var extend = BitConverter.ToUInt32(buffer, position + 2);

                if (extend != uint.MaxValue && isExtendStart(extend) == false) continue;

                next[position] = behind;
                counts[position] = 1 + (behind < end ? counts[behind] : 0);

                // a block from another page can also end where the content ends
                // The last bytes of a document can look like a block as well, so the first one counts if both rows are as long.
                if (first < 0 || counts[position] >= counts[first]) first = position;
            }

            // Only a number at the end of a damaged document can be such a block, and nothing in front of it is one. Blocks with
            // indexes that follow each other are real.
            if (first >= 0 && BitConverter.ToUInt32(buffer, first + 2) != uint.MaxValue && IsNumber(buffer, first))
            {
                var behind = next[first] < end ? next[first] : -1;

                if (behind < 0 || BitConverter.ToUInt16(buffer, behind) != BitConverter.ToUInt16(buffer, first) + 1) first = behind;
            }

            // The bytes of a document can hold blocks as well. An intact document around them is the real one, with the blocks in front of it.
            var isInside = false;

            for (var position = first - 1; position > start; position--)
            {
                if (next[position] == 0) continue;

                var isAround = next[position] > first && DataReaderV7.IsDocument(buffer.Skip(position + 8).Take(next[position] - position - 8).ToArray());

                if (isAround == false && (isInside == false || next[position] != first)) continue;

                first = position;
                isInside = true;
            }

            // the damage reaches the end, or the zeros behind it have a changed bit
            if (first < 0 && isStartLost == false)
            {
                var damaged = items[items.Count - 1];
                var single = Enumerable.Range(damaged + 1, Math.Max(0, end - damaged - 1))
                    .Where(x => IsExtendBlock(buffer, x, isExtendStart))
                    .Take(2).ToList();

                if (single.Count == 1) return single;
            }

            // In an encrypted page, one changed bit damages 16 bytes, and one bit in the 16 behind them. If all documents are in extend
            // pages, an intact block can be between the two, in front of one damaged block.
            if (isStartLost == false && first > start + 16 && IsExtendBlock(buffer, first - 16, isExtendStart)) result.Add(first - 16);

            for (var position = first; position > 0 && position < end; position = next[position]) result.Add(position);

            // between two damaged parts, only a complete document proves a block
            var last = result.Count > 0 ? result[0] : end;
            var between = new List<int>();

            for (var position = items[items.Count - 1] + 1; position < last; position++)
            {
                var behind = GetNextBlock(buffer, position, -1, 0, 0);

                if (behind <= position + 8 || behind > last || BitConverter.ToUInt16(buffer, position) > MAX_BLOCK_INDEX) continue;
                if (DataReaderV7.IsDocument(buffer.Skip(position + 8).Take(behind - position - 8).ToArray()) == false) continue;

                between.Add(position);
                position = behind - 1;
            }

            result.InsertRange(0, between);

            return result;
        }
    }
}
