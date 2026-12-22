using System;
using System.Collections.Generic;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Represent a index node inside a Index Page
    /// </summary>
    internal class IndexNode
    {
        /// <summary>
        /// Fixed length of IndexNode (12 bytes)
        /// </summary>
        private const int INDEX_NODE_FIXED_SIZE = 1 + // Slot [1 byte]
                                                  1 + // Levels [1 byte]
                                                  PageAddress.SIZE + // DataBlock (5 bytes)
                                                  PageAddress.SIZE; // NextNode (5 bytes)

        internal const int P_SLOT = 0; // 00-00 [byte]
        internal const int P_LEVELS = 1; // 01-01 [byte]
        internal const int P_DATA_BLOCK = 2; // 02-06 [PageAddress]
        internal const int P_NEXT_NODE = 7; // 07-11 [PageAddress]
        private const int P_PREV_NEXT = 12; // 12-(_level * 5 [PageAddress] * 2 [prev-next])

        /// <summary>
        /// Key offset in the node: just after the links of its last level
        /// </summary>
        internal static int KeyOffset(byte levels) => LinkOffset(levels, Query.Descending);

        /// <summary>
        /// Offset in the node of the Next (order == 1) OR Prev (order == -1) link in one level
        /// </summary>
        internal static int LinkOffset(int level, int order) =>
            P_PREV_NEXT + (level * PageAddress.SIZE * 2) + (order == Query.Ascending ? PageAddress.SIZE : 0);

        // Used to write this node and to read its upper links: a safepoint can release the page.
        private readonly IndexNodeCursor _cursor;

        // Callers follow these links after a yield, when the page can be gone.
        private PageAddress _prev0;
        private PageAddress _next0;

        /// <summary>
        /// Position of this node inside a IndexPage (not persist)
        /// </summary>
        public PageAddress Position => _cursor.Position;

        /// <summary>
        /// Index slot reference in CollectionIndex [1 byte]
        /// </summary>
        public byte Slot { get; }

        /// <summary>
        /// Skip-list levels (array-size) (1-32) - [1 byte]
        /// </summary>
        public byte Levels => _cursor.Levels;

        /// <summary>
        /// The object value that was indexed (max 255 bytes value)
        /// </summary>
        public BsonValue Key { get; }

        /// <summary>
        /// Reference for a datablock address
        /// </summary>
        public PageAddress DataBlock { get; }

        /// <summary>
        /// Single linked-list for all nodes from a single document [5 bytes]
        /// </summary>
        public PageAddress NextNode { get; private set; }

        /// <summary>
        /// Link to prev value (used in skip lists). See <see cref="GetNextPrev"/>
        /// </summary>
        public Links Prev => new Links(this, Query.Descending);

        /// <summary>
        /// Link to next value (used in skip lists). See <see cref="GetNextPrev"/>
        /// </summary>
        public Links Next => new Links(this, Query.Ascending);

        /// <summary>
        /// Get index page reference
        /// </summary>
        public IndexPage Page => _cursor.Page;

        /// <summary>
        /// The node in its page: valid only while the page is held (see <see cref="IndexNodeCursor"/>)
        /// </summary>
        internal IndexNodeCursor Cursor => _cursor;

        /// <summary>
        /// Calculate how many bytes this node will need on page segment
        /// </summary>
        public static int GetNodeLength(byte level, BsonValue key, out int keyLength)
        {
            keyLength = GetKeyLength(key, true);

            return INDEX_NODE_FIXED_SIZE +
                (level * 2 * PageAddress.SIZE) + // prev/next
                keyLength; // key
        }

        /// <summary>
        /// Get how many bytes will be used to store this value. Must consider:
        /// [1 byte] - BsonType
        /// [1 byte] - KeyLength (used only in String|Byte[])
        /// [N bytes] - BsonValue in bytes (0-254)
        /// </summary>
        public static int GetKeyLength(BsonValue key, bool recalc)
        {
            return 1 +
                ((key.IsString || key.IsBinary) ? 1 : 0) +
                key.GetBytesCount(recalc);
        }

        /// <summary>
        /// Read index node from its page. The node owns a copy of its key, its data block, its next node and its level
        /// zero links
        /// </summary>
        public IndexNode(IndexNodeCursor cursor)
        {
            _cursor = cursor;

            this.Slot = cursor.ReadSlot();
            this.DataBlock = cursor.ReadDataBlock();
            this.NextNode = cursor.ReadNextNode();

            if (cursor.Levels > 0)
            {
                _prev0 = cursor.ReadLink(0, Query.Descending);
                _next0 = cursor.ReadLink(0, Query.Ascending);
            }

            this.Key = cursor.ReadKey();
        }

        /// <summary>
        /// Create new index node and persist into page segment
        /// </summary>
        public IndexNode(IndexPage page, byte index, BufferSlice segment, byte slot, byte levels, BsonValue key, PageAddress dataBlock)
        {
            _cursor = new IndexNodeCursor(page, index, segment, levels);

            this.Slot = slot;
            this.DataBlock = dataBlock;
            this.NextNode = PageAddress.Empty;
            this.Key = key;

            // persist in buffer read only data
            segment.Write(slot, P_SLOT);
            segment.Write(levels, P_LEVELS);
            segment.Write(dataBlock, P_DATA_BLOCK);
            segment.Write(this.NextNode, P_NEXT_NODE);

            for (var i = 0; i < levels; i++)
            {
                this.SetPrev((byte)i, PageAddress.Empty);
                this.SetNext((byte)i, PageAddress.Empty);
            }

            segment.WriteIndexKey(key, KeyOffset(levels));

            page.IsDirty = true;
        }

        /// <summary>
        /// Create a fake index node used only in Virtual Index runner
        /// </summary>
        public IndexNode(BsonDocument doc)
        {
            this.Slot = 0;
            this.DataBlock = PageAddress.Empty;
            this.NextNode = PageAddress.Empty;

            // index node key IS document
            this.Key = doc;
        }

        /// <summary>
        /// Update NextNode pointer (update in buffer too). Also, set page as dirty
        /// </summary>
        public void SetNextNode(PageAddress value)
        {
            this.NextNode = value;

            _cursor.SetNextNode(value);
        }

        /// <summary>
        /// Update Prev[index] pointer (update in buffer too). Also, set page as dirty
        /// </summary>
        public void SetPrev(byte level, PageAddress value)
        {
            _cursor.SetLink(level, Query.Descending, value);

            if (level == 0) _prev0 = value;
        }

        /// <summary>
        /// Update Next[index] pointer (update in buffer too). Also, set page as dirty
        /// </summary>
        public void SetNext(byte level, PageAddress value)
        {
            _cursor.SetLink(level, Query.Ascending, value);

            if (level == 0) _next0 = value;
        }

        /// <summary>
        /// Returns Next (order == 1) OR Prev (order == -1). The node owns its level zero links. Upper levels are read
        /// from the page: never after a yield or a safepoint
        /// </summary>
        public PageAddress GetNextPrev(int level, int order)
        {
            if (level >= this.Levels) throw new IndexOutOfRangeException();
            if (level > 0) return _cursor.ReadLink(level, order);

            return order == Query.Ascending ? _next0 : _prev0;
        }

        public override string ToString()
        {
            return $"Pos: [{this.Position}] - Key: {this.Key}";
        }

        internal readonly struct Links
        {
            private readonly IndexNode _node;
            private readonly int _order;

            internal Links(IndexNode node, int order)
            {
                _node = node;
                _order = order;
            }

            public PageAddress this[int level] => _node.GetNextPrev(level, _order);
        }
    }
}
