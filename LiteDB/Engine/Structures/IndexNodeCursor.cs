using System;
using System.Text;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Place of an index node in its page: reads links, compares the key and updates links without creating an
    /// <see cref="IndexNode"/>. Use it only while the snapshot holds the page and before the next insert into or
    /// delete from that page. Never read through it after a yield or a safepoint.
    /// </summary>
    internal readonly struct IndexNodeCursor
    {
        private readonly IndexPage _page;
        private readonly ushort _offset;

        public readonly byte Levels;
        public readonly PageAddress Position;

        /// <summary>
        /// Locate an existing node and check its segment
        /// </summary>
        public IndexNodeCursor(IndexPage page, byte index)
        {
            page.Locate(index, out _offset, out _);

            _page = page;
            this.Position = new PageAddress(page.PageID, index);
            this.Levels = page.SegmentBuffer.ReadByte(_offset + IndexNode.P_LEVELS);

            this.CheckLinks();
        }

        /// <summary>
        /// Use the segment of a new node
        /// </summary>
        public IndexNodeCursor(IndexPage page, byte index, BufferSlice segment, byte levels)
        {
            _page = page;
            _offset = (ushort)(segment.Offset - page.SegmentBuffer.Offset);
            this.Position = new PageAddress(page.PageID, index);
            this.Levels = levels;
        }

        /// <summary>
        /// True for an empty address. Any other use of an empty cursor throws a NullReferenceException
        /// </summary>
        public bool IsEmpty => _page == null;

        public IndexPage Page => _page;

        // offset of the key in the page
        private int KeyStart => _offset + IndexNode.KeyOffset(this.Levels);

        public byte ReadSlot() => _page.SegmentBuffer.ReadByte(_offset + IndexNode.P_SLOT);

        public PageAddress ReadDataBlock() => _page.SegmentBuffer.ReadPageAddress(_offset + IndexNode.P_DATA_BLOCK);

        public PageAddress ReadNextNode() => _page.SegmentBuffer.ReadPageAddress(_offset + IndexNode.P_NEXT_NODE);

        /// <summary>
        /// Returns Next (order == 1) OR Prev (order == -1)
        /// </summary>
        public PageAddress ReadLink(int level, int order)
        {
            var buffer = _page.SegmentBuffer;

            // a damaged link can reach a node that does not have this level
            if (level >= this.Levels) throw new IndexOutOfRangeException();

            return buffer.ReadPageAddress(_offset + IndexNode.LinkOffset(level, order));
        }

        /// <summary>
        /// Update Next (order == 1) OR Prev (order == -1). Also, set page as dirty
        /// </summary>
        public void SetLink(int level, int order, PageAddress value)
        {
            var buffer = _page.SegmentBuffer;

            ENSURE(level <= this.Levels, "out of index in level");

            if (level == this.Levels) throw new IndexOutOfRangeException();

            buffer.Write(value, _offset + IndexNode.LinkOffset(level, order));

            _page.IsDirty = true;
        }

        /// <summary>
        /// Update NextNode pointer. Also, set page as dirty
        /// </summary>
        public void SetNextNode(PageAddress value)
        {
            _page.SegmentBuffer.Write(value, _offset + IndexNode.P_NEXT_NODE);

            _page.IsDirty = true;
        }

        /// <summary>
        /// Decode the key into a value that owns its content
        /// </summary>
        public BsonValue ReadKey()
        {
            var buffer = _page.SegmentBuffer;

            ExtendedLengthHelper.ReadLength(buffer[this.KeyStart], 0, out var type, out _);

            // containers are read up to the end of the node segment
            return type == BsonType.Document || type == BsonType.Array ?
                _page.Get(this.Position.Index).ReadIndexKey(IndexNode.KeyOffset(this.Levels)) :
                buffer.ReadIndexKey(this.KeyStart);
        }

        /// <summary>
        /// Throw what <see cref="ReadKey"/> throws for a damaged key
        /// </summary>
        public void CheckKey()
        {
            if (this.TryGetSimpleKey(out _, out _, out _) == false) this.ReadKey();
        }

        /// <summary>
        /// Same result as ReadKey().CompareTo(value, collation), but most keys are compared in the page
        /// </summary>
        public int CompareKey(BsonValue value, Collation collation)
        {
            var buffer = _page.SegmentBuffer;

            if (this.TryGetSimpleKey(out var type, out var start, out var length))
            {
                switch (type)
                {
                    case BsonType.Int32 when value.IsNumber:
                        var int32 = buffer.ReadInt32(start);
                        return value.IsInt32 ? int32.CompareTo(value.AsInt32) : BsonNumberComparison.Compare(false, 0d, int32, value);

                    case BsonType.Int64 when value.IsNumber:
                        var int64 = buffer.ReadInt64(start);
                        return value.IsInt64 ? int64.CompareTo(value.AsInt64) : BsonNumberComparison.Compare(false, 0d, int64, value);

                    case BsonType.Double when value.IsNumber:
                        return BsonNumberComparison.Compare(true, buffer.ReadDouble(start), 0m, value);
                }

                // other types are ordered by type
                if (type != value.Type) return type < value.Type ? -1 : 1;

                switch (type)
                {
                    case BsonType.MinValue:
                    case BsonType.Null:
                    case BsonType.MaxValue:
                        return 0;

                    case BsonType.Guid:
                        return buffer.ReadGuid(start).CompareTo(value.AsGuid);

                    case BsonType.ObjectId:
                        BufferSliceExtensions.ReadObjectId(new ReadOnlySpan<byte>(buffer.Array, buffer.Offset + start, length),
                            out var timestamp, out var machine, out var pid, out var increment);
                        return ObjectId.Compare(timestamp, machine, pid, increment, value.AsObjectId);

#if NET8_0_OR_GREATER
                    case BsonType.String:
                        return CompareString(new ReadOnlySpan<byte>(buffer.Array, buffer.Offset + start, length), value.AsString, collation);
#endif
                }
            }

            return this.ReadKey().CompareTo(value, collation);
        }

#if NET8_0_OR_GREATER
        private static int CompareString(ReadOnlySpan<byte> key, string value, Collation collation)
        {
            // a key has at most 1023 bytes, and UTF-8 never decodes to more chars than bytes (even if it is invalid)
            Span<char> chars = stackalloc char[key.Length];

            return collation.Compare(chars.Slice(0, Encoding.UTF8.GetChars(key, chars)), value);
        }
#endif

        /// <summary>
        /// Find the content of a key that always decodes: its type has no invalid content and it fits in the buffer
        /// </summary>
        private bool TryGetSimpleKey(out BsonType type, out int start, out int length)
        {
            var buffer = _page.SegmentBuffer;
            var available = buffer.Array.Length - buffer.Offset - this.KeyStart;

            type = default;
            start = this.KeyStart + 1;
            length = 0;

            // decoding always reads 2 bytes, even if the type does not use the second one
            if (available < 2) return false;

            ExtendedLengthHelper.ReadLength(buffer[this.KeyStart], buffer[start], out type, out var extendedLength);

            switch (type)
            {
                case BsonType.MinValue:
                case BsonType.Null:
                case BsonType.MaxValue:
                    break;

                case BsonType.Boolean: length = 1; break;
                case BsonType.Int32: length = 4; break;

                case BsonType.Int64:
                case BsonType.Double:
                case BsonType.DateTime:
                    length = 8;
                    break;

                case BsonType.ObjectId: length = 12; break;
                case BsonType.Guid: length = 16; break;

                case BsonType.String:
                case BsonType.Binary:
                    start++; // for byte length
                    length = extendedLength;
                    break;

                default: return false;
            }

            return start + length <= this.KeyStart + available;
        }

        /// <summary>
        /// A damaged node can have links after the end of the buffer: fail before any of its links is used
        /// </summary>
        private void CheckLinks()
        {
            var buffer = _page.SegmentBuffer;

            if (buffer.Offset + this.KeyStart <= buffer.Array.Length) return;

            this.ReadDataBlock();
            this.ReadNextNode();

            for (var level = 0; level < this.Levels; level++)
            {
                this.ReadLink(level, Query.Descending);
                this.ReadLink(level, Query.Ascending);
            }
        }
    }
}
