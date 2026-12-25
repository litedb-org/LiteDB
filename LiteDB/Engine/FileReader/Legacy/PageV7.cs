using System;
using System.Collections.Generic;

namespace LiteDB.Engine
{
    /// <summary>
    /// Address of an index node or data block in a v7 datafile: [uint, ushort]
    /// </summary>
    internal readonly struct AddressV7 : IEquatable<AddressV7>
    {
        public readonly uint PageID;
        public readonly ushort Index;

        public AddressV7(uint pageID, ushort index)
        {
            this.PageID = pageID;
            this.Index = index;
        }

        public bool IsEmpty => this.PageID == uint.MaxValue;

        public bool Equals(AddressV7 other) => this.PageID == other.PageID && this.Index == other.Index;

        public override bool Equals(object obj) => obj is AddressV7 other && this.Equals(other);

        public override int GetHashCode() => unchecked((int)(this.PageID * 397) ^ this.Index);

        public override string ToString() => this.IsEmpty ? "(empty)" : this.PageID + ":" + this.Index;
    }

    /// <summary>
    /// One 4k page of a v7 datafile. Parsing never throws: a page with damaged content keeps the items
    /// read before the damage, and <see cref="Damage"/> tells what is wrong with the rest.
    /// </summary>
    internal sealed class PageV7
    {
        public const int PAGE_SIZE = 4096;
        public const int PAGE_HEADER_SIZE = 25;

        /// <summary>
        /// Bytes of a document in each extend page. Only the last page of a chain holds less.
        /// </summary>
        public const int EXTEND_DATA_SIZE = PAGE_SIZE - PAGE_HEADER_SIZE;

        public const byte TYPE_HEADER = 1;
        public const byte TYPE_COLLECTION = 2;
        public const byte TYPE_INDEX = 3;
        public const byte TYPE_DATA = 4;
        public const byte TYPE_EXTEND = 5;

        /// <summary>
        /// Number of indexes that a collection page has room for
        /// </summary>
        public const int COLLECTION_INDEXES = 16;
        private const int MAX_NODE_LEVELS = 32;

        /// <summary>
        /// Position of the page in the file
        /// </summary>
        public uint PageID { get; }

        /// <summary>
        /// The id in the page header. v4 never checks it. If it is not the position, one of them is damaged, or
        /// the page was written to a wrong place: use the content only if something else confirms it.
        /// </summary>
        public uint NamedPageID { get; }

        public bool IsMisnamed => this.NamedPageID != this.PageID;

        public byte PageType { get; }
        public uint PrevPageID { get; }
        public uint NextPageID { get; }
        public ushort ItemCount { get; }

        /// <summary>
        /// Why the content could not be read to its end. Null when the page is intact.
        /// </summary>
        public string Damage { get; private set; }

        /// <summary>
        /// The page that the header names exists and has the same type, so the content can belong there
        /// </summary>
        public bool IsAmbiguous { get; }

        // header page
        public uint LastPageID { get; private set; }
        public ushort UserVersion { get; private set; }
        public byte[] Password { get; private set; }
        public byte[] Salt { get; private set; }
        public List<KeyValuePair<string, uint>> Collections { get; private set; }

        // collection page
        public string CollectionName { get; private set; }
        public long DocumentCount { get; private set; }
        public List<CollectionIndexV7> Indexes { get; } = new List<CollectionIndexV7>();

        // index page
        public List<IndexNodeV7> Nodes { get; } = new List<IndexNodeV7>();

        // data page
        public List<DataBlockV7> Blocks { get; } = new List<DataBlockV7>();

        /// <summary>
        /// The header and the first documents of this data page are lost
        /// </summary>
        public bool IsStartLost { get; }

        /// <summary>
        /// Number of blocks that were found behind the damaged part of the page
        /// </summary>
        public int LastBlocks { get; private set; }

        // extend page

        /// <summary>
        /// All bytes behind the page header of an extend page. The number of items can be damaged.
        /// </summary>
        public byte[] Data { get; private set; }

        public PageV7(uint pageID, byte[] buffer, PageRepairV7 repair = null, bool isAmbiguous = false, Func<uint, bool> isExtendStart = null)
        {
            this.IsAmbiguous = isAmbiguous;
            this.IsStartLost = repair?.IsStart == true;

            var reader = new ByteReader(buffer);

            this.PageID = pageID;
            this.NamedPageID = reader.ReadUInt32();
            this.PageType = reader.ReadByte();
            this.PrevPageID = reader.ReadUInt32();
            this.NextPageID = reader.ReadUInt32();
            this.ItemCount = reader.ReadUInt16();

            // the header can count more items than there are
            var items = repair != null && repair.Items >= 0 ? repair.Items : this.ItemCount;

            // skip freeByte + reserved
            reader.Skip(2 + 8);

            try
            {
                switch (this.PageType)
                {
                    case TYPE_HEADER: this.ReadHeader(reader, buffer); break;
                    case TYPE_COLLECTION: this.ReadCollection(reader, buffer); break;
                    case TYPE_INDEX: this.ReadNodes(reader, buffer, items); CheckRest(reader, buffer, buffer.Length); break;
                    case TYPE_DATA: this.ReadBlocks(reader, items); CheckRest(reader, buffer, buffer.Length); break;
                    case TYPE_EXTEND: this.Data = reader.ReadBytes(EXTEND_DATA_SIZE); break;
                }

            }
            catch (Exception ex)
            {
                // only memory is read here, so any failure is caused by the content of the page
                this.Damage = ex is LiteException ? ex.Message : "a number in it is out of range";

                if (this.PageType == TYPE_DATA && isExtendStart != null) this.ReadLastBlocks(buffer, isExtendStart);
            }

            if (repair != null && repair.Items >= 0) this.Damage = repair.Message;
        }

        public IndexNodeV7 FindNode(ushort index) => this.Nodes.Find(x => x.Position.Index == index);

        /// <summary>
        /// Blocks with this index. There is more than one only if an index is damaged.
        /// </summary>
        public List<DataBlockV7> FindBlocks(ushort index) => this.Blocks.FindAll(x => x.Position.Index == index);

        public static LiteException Damaged(string message) => new LiteException(LiteException.INVALID_DATABASE, message);

        private void ReadHeader(ByteReader reader, byte[] buffer)
        {
            this.Collections = new List<KeyValuePair<string, uint>>();

            var info = reader.ReadString(HeaderPage.HEADER_INFO.Length);
            var version = reader.ReadByte();

            // a header without salt is refused by the page reader
            if (string.CompareOrdinal(info, HeaderPage.HEADER_INFO) != 0 || version != 7) return;

            // skip ChangeID + FreeEmptyPageID
            reader.Skip(2 + 4);

            this.LastPageID = reader.ReadUInt32();
            this.UserVersion = reader.ReadUInt16();
            this.Password = reader.ReadBytes(20);
            this.Salt = reader.ReadBytes(16);

            var count = reader.ReadByte();

            for (var i = 0; i < count; i++)
            {
                var name = reader.ReadString();

                this.Collections.Add(new KeyValuePair<string, uint>(name, reader.ReadUInt32()));
            }

            // the last byte is the recovery flag
            CheckRest(reader, buffer, buffer.Length - 1);
        }

        private void ReadCollection(ByteReader reader, byte[] buffer)
        {
            this.CollectionName = reader.ReadString();
            this.DocumentCount = reader.ReadInt64();

            // skip FreeDataPageID
            reader.Skip(4);

            var wrong = 0;
            var damaged = -1;

            for (var slot = 0; slot < COLLECTION_INDEXES; slot++)
            {
                var field = reader.ReadString();
                var eq = field.IndexOf('=');

                var index = new CollectionIndexV7
                {
                    Slot = slot,
                    Name = eq > 0 ? field.Substring(0, eq) : field,
                    Expression = eq > 0 ? field.Substring(eq + 1) : "$." + field,
                    UniqueFlag = reader.ReadByte(),
                    Head = ReadAddress(reader),
                    Tail = ReadAddress(reader)
                };

                // skip FreeIndexPageID
                reader.Skip(4);

                // the _id index is always in the first slot, whatever a damaged name says
                if (field.Length > 0 || slot == 0) this.Indexes.Add(index);

                // One damaged address hides nothing. A wrong length can hide indexes behind it: it moves all others, so what
                // follows looks like free slots without the mark of a free slot.
                if (field.Length == 0 ? index.Head.IsEmpty == false : index.Head.PageID < 2) wrong++;

                if (wrong <= 1 && field.IndexOf('\0') < 0 && (slot > 0 || index.Name == "_id")) continue;

                // if all entries behind it are valid, its length is right, and only its own values are damaged
                if (damaged >= 0 || new CollectionPageRepairV7(buffer).IsIntactFrom(slot + 1, reader.Position) == false)
                {
                    throw Damaged("an entry in its list of indexes is not valid");
                }

                damaged = slot;
                wrong = 0;
            }

            if (damaged >= 0) throw Damaged($"entry {damaged + 1} in its list of indexes is not valid");
        }

        private void ReadNodes(ByteReader reader, byte[] buffer, int count)
        {
            for (var i = 0; i < count; i++)
            {
                var position = new AddressV7(this.PageID, reader.ReadUInt16());
                var levels = reader.ReadByte();
                var slot = reader.ReadByte();

                if (levels == 0 || levels > MAX_NODE_LEVELS) throw LiteException.InvalidFormat("node levels");

                // skip PrevNode + NextNode
                reader.Skip(6 + 6);

                var keyLength = reader.ReadUInt16();
                var keyPosition = reader.Position;

                // skip DataType + KeyValue
                reader.Skip(1 + keyLength);

                var node = new IndexNodeV7(buffer, keyPosition, keyLength)
                {
                    Position = position,
                    Slot = slot,
                    DataBlock = ReadAddress(reader),
                    Prev = new AddressV7[levels],
                    Next = new AddressV7[levels]
                };

                for (var level = 0; level < levels; level++)
                {
                    node.Prev[level] = ReadAddress(reader);
                    node.Next[level] = ReadAddress(reader);
                }

                this.Nodes.Add(node);
            }
        }

        private void ReadBlocks(ByteReader reader, int count)
        {
            for (var i = 0; i < count; i++)
            {
                var block = this.ReadBlock(reader);

                // a block can have a damaged link, but a second block with index 0 is only the zeros behind the last one
                if (block.Data.Length == 0 && block.ExtendPageID == 0 && block.Position.Index == 0 && this.FindBlocks(0).Count > 0) throw Damaged("only zeros follow");

                this.Blocks.Add(block);
            }
        }

        private DataBlockV7 ReadBlock(ByteReader reader) => new DataBlockV7
        {
            Position = new AddressV7(this.PageID, reader.ReadUInt16()),
            Place = new AddressV7(this.PageID, (ushort)this.Blocks.Count),
            ExtendPageID = reader.ReadUInt32(),
            Data = reader.ReadBytes(reader.ReadUInt16())
        };

        /// <summary>
        /// Damage of a data page hides the blocks behind it only if nothing tells where they start
        /// </summary>
        private void ReadLastBlocks(byte[] buffer, Func<uint, bool> isExtendStart)
        {
            var positions = PageRepairV7.FindLastBlocks(buffer, isExtendStart);

            if (positions.Count == 0) return;

            // what was read from there started in the damaged part
            var end = PAGE_HEADER_SIZE;
            var known = this.Blocks.FindIndex(x => (end += 8 + x.Data.Length) > positions[0]);

            if (known >= 0) this.Blocks.RemoveRange(known, this.Blocks.Count - known);

            foreach (var position in positions) this.Blocks.Add(this.ReadBlock(new ByteReader(buffer) { Position = position }));

            this.LastBlocks = positions.Count;
        }

        /// <summary>
        /// v4 writes zeros behind the last item. Anything else there is an item that a damaged count hides.
        /// </summary>
        private static void CheckRest(ByteReader reader, byte[] buffer, int end)
        {
            for (var i = reader.Position; i < end; i++)
            {
                if (buffer[i] != 0) throw Damaged("there is more content than its header counts");
            }
        }

        private static AddressV7 ReadAddress(ByteReader reader) => new AddressV7(reader.ReadUInt32(), reader.ReadUInt16());
    }

    internal sealed class CollectionIndexV7
    {
        public int Slot { get; set; }
        public string Name { get; set; }
        public string Expression { get; set; }

        /// <summary>
        /// 1 for a unique index and 0 for others. Any other value is damaged.
        /// </summary>
        public byte UniqueFlag { get; set; }

        public bool IsUnique => this.UniqueFlag == 1;

        public AddressV7 Head { get; set; }
        public AddressV7 Tail { get; set; }
    }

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
                if (_buffer[_keyPosition] == (byte)BsonType.DateTime) return this.ReadDate();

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
