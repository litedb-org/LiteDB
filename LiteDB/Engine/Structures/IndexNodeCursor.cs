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
        private readonly ushort _length;

        public readonly byte Levels;
        public readonly PageAddress Position;

        /// <summary>
        /// Locate an existing node. Its links and the first byte of its key are in its segment, or this fails
        /// </summary>
        public IndexNodeCursor(IndexPage page, byte index)
        {
            page.Locate(index, out _offset, out _length);

            _page = page;
            this.Position = new PageAddress(page.PageID, index);
            this.Levels = _length > IndexNode.P_LEVELS ? page.SegmentBuffer.ReadByte(_offset + IndexNode.P_LEVELS) : (byte)0;

            // The shortest key is its type byte
            ENSURE(this.Levels > 0 && this.Levels <= MAX_LEVEL_LENGTH && IndexNode.KeyOffset(this.Levels) < _length, "index node has invalid levels");
        }

        /// <summary>
        /// Use the segment of a new node
        /// </summary>
        public IndexNodeCursor(IndexPage page, byte index, BufferSlice segment, byte levels)
        {
            _page = page;
            _offset = (ushort)(segment.Offset - page.SegmentBuffer.Offset);
            _length = (ushort)segment.Count;
            this.Position = new PageAddress(page.PageID, index);
            this.Levels = levels;
        }

        /// <summary>
        /// True for an empty address. Any other use of an empty cursor throws a NullReferenceException
        /// </summary>
        public bool IsEmpty => _page == null;

        public IndexPage Page => _page;

        /// <summary>
        /// Bytes of this node in its page
        /// </summary>
        public int Length => _length;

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

            ENSURE(level < this.Levels, "index node has fewer levels than the link to it");

            return buffer.ReadPageAddress(_offset + IndexNode.LinkOffset(level, order));
        }

        /// <summary>
        /// Update Next (order == 1) OR Prev (order == -1). Also, set page as dirty
        /// </summary>
        public void SetLink(int level, int order, PageAddress value)
        {
            var buffer = _page.SegmentBuffer;

            ENSURE(level < this.Levels, "out of index in level");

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

        public void SetSlot(byte slot)
        {
            _page.SegmentBuffer.Write(slot, _offset + IndexNode.P_SLOT);

            _page.IsDirty = true;
        }

        /// <summary>
        /// Write another key, which must have exactly the size of the current one. Also, set page as dirty
        /// </summary>
        public void SetKey(BsonValue key)
        {
            _page.SegmentBuffer.WriteIndexKey(key, this.KeyStart);

            _page.IsDirty = true;
        }

        /// <summary>
        /// Type of the key, without checking its content
        /// </summary>
        public BsonType ReadKeyType()
        {
            ExtendedLengthHelper.ReadLength(_page.SegmentBuffer[this.KeyStart], 0, out var type, out _);

            return type;
        }

        /// <summary>
        /// Decode the key into a value that owns its content
        /// </summary>
        public BsonValue ReadKey()
        {
            try
            {
                // a key that is known to fit needs no slice of the node that stops its decoder
                return this.TryGetSimpleKey(out _, out _, out _) ?
                    _page.SegmentBuffer.ReadIndexKey(this.KeyStart) :
                    _page.Get(this.Position.Index).ReadIndexKey(IndexNode.KeyOffset(this.Levels));
            }
            catch (Exception ex) when (StorageDamage.IsDecodeFailure(ex))
            {
                throw this.Damaged(ex);
            }
        }

        private LiteException Damaged(Exception cause) =>
            StorageDamage.Report(cause, $"index node {this.Position.Index} on page {this.Position.PageID}");

        /// <summary>
        /// Throw what <see cref="ReadKey"/> throws for a damaged key
        /// </summary>
        public void CheckKey()
        {
            if (!this.TryGetSimpleKey(out var type, out _, out _) || type == BsonType.String) this.ReadKey();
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

                // other types are ordered by type, with MaxValue above Vector although the number of Vector is higher
                if (type == BsonType.MaxValue && value.Type != BsonType.MaxValue) return 1;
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
                        return this.CompareString(new ReadOnlySpan<byte>(buffer.Array, buffer.Offset + start, length), value.AsString, collation);
#endif
                }
            }

            return this.ReadKey().CompareTo(value, collation);
        }

#if NET8_0_OR_GREATER
        private int CompareString(ReadOnlySpan<byte> key, string value, Collation collation)
        {
            // a key has at most 1023 bytes, and UTF-8 never decodes to more chars than bytes
            Span<char> chars = stackalloc char[key.Length];
            int count;

            try
            {
                count = StringEncoding.UTF8.GetChars(key, chars);
            }
            catch (Exception ex) when (StorageDamage.IsDecodeFailure(ex))
            {
                throw this.Damaged(ex);
            }

            return collation.Compare(chars.Slice(0, count), value);
        }
#endif

        /// <summary>
        /// Find the content of a key with a simple type that fits in its node. Only a text can still be invalid
        /// </summary>
        private bool TryGetSimpleKey(out BsonType type, out int start, out int length)
        {
            var buffer = _page.SegmentBuffer;
            type = default;
            start = this.KeyStart + 1;
            length = 0;

            // the footer of the page follows its last node, so there is always a second byte to read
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

            return start + length <= _offset + _length;
        }
    }
}
