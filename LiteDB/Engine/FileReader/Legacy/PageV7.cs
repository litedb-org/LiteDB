using System;
using System.Collections.Generic;
using System.Linq;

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

        /// <summary>
        /// The bytes at this position are an address that v4 can have written: a page of the file, or nothing
        /// </summary>
        public static bool IsValid(byte[] buffer, int position, long pages)
        {
            var pageID = BitConverter.ToUInt32(buffer, position);

            return pageID == uint.MaxValue ? BitConverter.ToUInt16(buffer, position + 4) == ushort.MaxValue : pageID > 1 && pageID < pages;
        }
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
        private bool _areIndexesRead;

        public string CollectionName { get; private set; }
        public long DocumentCount { get; private set; }
        public List<CollectionIndexV7> Indexes { get; } = new List<CollectionIndexV7>();

        /// <summary>
        /// What is lost at the start of a collection page, if all indexes could still be read
        /// </summary>
        public string StartDamage { get; private set; }

        // index page
        public List<IndexNodeV7> Nodes { get; } = new List<IndexNodeV7>();

        /// <summary>
        /// Number of entries that were found behind the damaged part of the page
        /// </summary>
        public int LastNodes { get; private set; }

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

        /// <summary>
        /// The block was found behind the damaged part of the page
        /// </summary>
        public bool IsBehindDamage(DataBlockV7 block) => block.Place.Index >= this.Blocks.Count - this.LastBlocks;

        // extend page

        /// <summary>
        /// All bytes behind the page header of an extend page. The number of items can be damaged.
        /// </summary>
        public byte[] Data { get; private set; }

        public PageV7(uint pageID, byte[] buffer, PageRepairV7 repair = null, bool isAmbiguous = false, LostPartsV7 lostParts = null)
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

                if (this.PageType == TYPE_DATA && lostParts != null) this.ReadLastBlocks(buffer, lostParts.FindBlocks(pageID, buffer));
                if (this.PageType == TYPE_COLLECTION) this.ReadLastIndexes(buffer, lostParts);
                if (this.PageType == TYPE_INDEX && lostParts != null && (items == 0 || this.Nodes.Count < items)) this.ReadLastNodes(buffer, lostParts.FindNodes(pageID, buffer));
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

            this.ReadIndexes(reader, buffer, 0);
        }

        private void ReadIndexes(ByteReader reader, byte[] buffer, int first)
        {
            var wrong = 0;
            var damaged = -1;
            var isNameLost = false;

            for (var slot = first; slot < COLLECTION_INDEXES; slot++)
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

                isNameLost |= field.Length == 0 && index.Head.IsEmpty == false;

                if (wrong <= 1 && field.IndexOf('\0') < 0 && (slot > 0 || index.Name == "_id")) continue;

                // if all entries behind it are valid, its length is right, and only its own values are damaged
                if (damaged >= 0 || new CollectionPageRepairV7(buffer).IsIntactFrom(slot + 1, reader.Position) == false)
                {
                    throw Damaged("an entry in its list of indexes is not valid");
                }

                damaged = slot;
                wrong = 0;
            }

            _areIndexesRead = true;

            if (damaged >= 0) throw Damaged($"entry {damaged + 1} in its list of indexes is not valid");

            // without its length, the rest of a name is behind the list
            if (isNameLost && new CollectionPageRepairV7(buffer).IsIntactFrom(COLLECTION_INDEXES, reader.Position) == false) throw Damaged("an entry in its list of indexes has no name");
        }

        /// <summary>
        /// The name of the collection or its first index is damaged. The list of indexes can still be complete.
        /// </summary>
        private void ReadLastIndexes(byte[] buffer, LostPartsV7 lostParts)
        {
            var hasName = CollectionPageRepairV7.IsValidName(this.CollectionName);

            // the damage hides no other index
            if (hasName && this.Indexes.Count > 0 && _areIndexesRead) return;

            var found = lostParts?.FindIndexes(this.PageID, buffer) ?? LostPartsV7.FindIndexes(buffer);
            var position = found.Key;
            var slot = found.Value;

            if (position < 0) return;

            if (hasName && this.Indexes.Count > 0 && this.Indexes[0].Name == "_id")
            {
                // the damage is behind the first index, or in its last bytes
                this.Damage = null;
                this.StartDamage = "a part of its list of indexes is lost";
                this.Indexes.RemoveAll(x => x.Slot >= slot);
                this.ReadIndexes(new ByteReader(buffer) { Position = position }, buffer, slot);
                return;
            }

            // the first index is intact, but the name does not end in front of it
            if (slot == 0) hasName = false;

            this.Damage = null;
            this.StartDamage = "the start of its list of indexes is lost";
            this.Indexes.Clear();

            if (hasName == false)
            {
                this.StartDamage = "its name and the number of its documents are lost, so nothing tells if documents are missing";
                this.CollectionName = null;
                this.DocumentCount = -1;
            }

            if (slot == 1)
            {
                // what is left of the _id index is in front of the next one
                var reader = new ByteReader(buffer) { Position = position - CollectionPageRepairV7.INDEX_SIZE + 1 };

                this.Indexes.Add(new CollectionIndexV7 { Slot = 0, Name = "_id", Expression = "$._id", UniqueFlag = 1, Head = ReadAddress(reader), Tail = ReadAddress(reader) });
            }

            this.ReadIndexes(new ByteReader(buffer) { Position = position }, buffer, slot);
        }

        /// <summary>
        /// Damage of an index page hides the entries behind it only if nothing tells where they start
        /// </summary>
        /// <param name="buffer">Content of the page</param>
        /// <param name="last">Position and number of these entries</param>
        private void ReadLastNodes(byte[] buffer, KeyValuePair<int, int> last)
        {
            var position = last.Key;

            if (position < 0) return;

            var known = this.Nodes.ToList();

            this.Nodes.Clear();
            this.ReadNodes(new ByteReader(buffer) { Position = position }, buffer, last.Value);
            this.LastNodes = last.Value;

            // what does not end in front of them started in the damaged part
            var indexes = new HashSet<ushort>(this.Nodes.Select(x => x.Position.Index));

            this.Nodes.InsertRange(0, known.TakeWhile(x => x.End <= position).Where(x => indexes.Contains(x.Position.Index) == false));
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

                node.End = reader.Position;
                this.Nodes.Add(node);
            }
        }

        private void ReadBlocks(ByteReader reader, int count)
        {
            var isMisled = false;

            for (var i = 0; i < count; i++)
            {
                var block = this.ReadBlock(reader);

                // a block can have a damaged link, but a second block with index 0 is only the zeros behind the last one
                if (block.Data.Length == 0 && block.ExtendPageID == 0 && block.Position.Index == 0 && this.FindBlocks(0).Count > 0) throw Damaged("only zeros follow");

                // a wrong length can lead into the next document, whose bytes then look like a block
                isMisled |= i > 0 && HasOtherLength(block) && HasOtherLength(this.Blocks[i - 1]);

                this.Blocks.Add(block);
            }

            if (isMisled) throw Damaged("the lengths of two documents are not valid");
        }

        /// <summary>
        /// A document has its length as well, and one in extend pages has no bytes here
        /// </summary>
        private static bool HasOtherLength(DataBlockV7 block) =>
            block.ExtendPageID != uint.MaxValue ? block.Data.Length > 0 || block.ExtendPageID < 2 : block.Data.Length < 4 || BitConverter.ToInt32(block.Data, 0) != block.Data.Length;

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
        private void ReadLastBlocks(byte[] buffer, ushort[] positions)
        {
            if (positions.Length == 0) return;

            var last = PAGE_HEADER_SIZE + this.Blocks.Sum(x => 8 + x.Data.Length);

            // A changed byte in the zeros behind the last block. The first block of a page has index 0, and there is only one.
            // If the header counts more blocks, they are not in the zeros.
            if (this.Blocks.Count > 0 && this.Blocks.Count + positions.Length > this.ItemCount && positions[0] >= last && BitConverter.ToUInt16(buffer, positions[0]) == 0 &&
                this.FindBlocks(0).Count > 0 && buffer.Skip(last).Take(positions[0] - last).All(x => x == 0)) return;

            // what was read from there started in the damaged part
            var end = PAGE_HEADER_SIZE;
            var known = this.Blocks.FindIndex(x => (end += 8 + x.Data.Length) > positions[0]);

            if (known >= 0) this.Blocks.RemoveRange(known, this.Blocks.Count - known);

            foreach (var position in positions) this.Blocks.Add(this.ReadBlock(new ByteReader(buffer) { Position = position }));

            this.LastBlocks = positions.Length;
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
}
