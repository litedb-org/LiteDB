using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB.Engine;
using LiteDB.Internals;
using static LiteDB.Constants;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A file in the format of the released 5.x packages (v8: no page checksums, indexes not yet migrated), held as
    /// plaintext pages so a test can damage one field of one structure and save the result, encrypted or not.
    /// </summary>
    internal sealed class DamagedLegacyFile
    {
        internal const string Rows = "rows";
        internal const string Others = "others";
        internal const string Free = "free";
        internal const int RowCount = 60;
        internal const int OtherCount = 5;

        private static readonly Lazy<byte[]> Healthy = new Lazy<byte[]>(Create);

        internal byte[] Bytes { get; private set; } = (byte[])Healthy.Value.Clone();
        internal uint PageCount => (uint)(this.Bytes.Length / PAGE_SIZE);
        internal BufferSlice Header => this.Page(0);

        internal static BsonDocument Row(int id) => new BsonDocument
        {
            ["_id"] = id,
            ["name"] = "name-" + id.ToString("D3"),
            ["group"] = id % 7,
            ["tags"] = new BsonArray("t" + id % 3, "u" + id % 5),
            ["price"] = (decimal)id / 4,
            // Rows 10, 20, ... need more than one data page
            ["payload"] = new string('p', id % 10 == 0 ? 9000 : 300)
        };

        internal static BsonDocument Other(int id) => new BsonDocument { ["_id"] = "other-" + id, ["value"] = id };

        private static byte[] Create()
        {
            using var data = new MemoryStream();
            using var log = new MemoryStream();
            var settings = new EngineSettings { DataStream = data, LogStream = log, CompactStorage = CompactStorageMode.Legacy };
            using (var db = new LiteDatabase(new LiteEngine(settings)))
            {
                var rows = db.GetCollection(Rows);
                rows.EnsureIndex("name", "$.name", true);
                rows.EnsureIndex("group", "$.group");
                rows.EnsureIndex("upper", "UPPER($.name)");
                rows.EnsureIndex("tags", "$.tags[*]");
                rows.Insert(Enumerable.Range(1, RowCount).Select(Row));
                db.GetCollection(Others).Insert(Enumerable.Range(1, OtherCount).Select(Other));
                // Leaves a list of free pages
                db.GetCollection(Free).Insert(Enumerable.Range(1, 40).Select(x => new BsonDocument { ["_id"] = x, ["p"] = new string('f', 2000) }));
                db.DropCollection(Free);
                db.Checkpoint();
            }
            using var legacy = ChecksumTestFiles.Copy(data.ToArray());
            ChecksumTestFiles.MakeLegacy(legacy, new MemoryStream(), null);
            var bytes = legacy.ToArray();
            var header = new BufferSlice(bytes, 0, PAGE_SIZE);
            Array.Clear(bytes, WalChecksum.SaltPosition, HeaderPage.P_INVALID_DATAFILE_STATE - WalChecksum.SaltPosition);
            Array.Resize(ref bytes, (int)(header.ReadUInt32(HeaderPage.P_LAST_PAGE_ID) + 1) * PAGE_SIZE);
            return bytes;
        }

        internal BufferSlice Page(uint pageID) => new BufferSlice(this.Bytes, (int)pageID * PAGE_SIZE, PAGE_SIZE);

        internal BufferSlice Segment(PageAddress address)
        {
            var page = this.Page(address.PageID);
            return page.Slice(page.ReadUInt16(BasePage.CalcPositionAddr(address.Index)), page.ReadUInt16(BasePage.CalcLengthAddr(address.Index)));
        }

        internal uint CollectionPageID(string collection) =>
            new HeaderPage(this.Buffer(0)).GetCollectionPageID(collection);

        internal CollectionPage Collection(string collection) =>
            new CollectionPage(this.Buffer(this.CollectionPageID(collection)));

        internal PageBuffer Buffer(uint pageID)
        {
            var bytes = new byte[PAGE_SIZE];
            System.Buffer.BlockCopy(this.Bytes, (int)pageID * PAGE_SIZE, bytes, 0, PAGE_SIZE);
            return new PageBuffer(bytes, 0, 0);
        }

        /// <summary>The pages of one type that belong to a collection.</summary>
        internal uint[] Pages(string collection, PageType type)
        {
            var colID = this.CollectionPageID(collection);
            return Enumerable.Range(1, (int)this.PageCount - 1).Select(x => (uint)x)
                .Where(x => this.Page(x)[BasePage.P_PAGE_TYPE] == (byte)type && this.Page(x).ReadUInt32(BasePage.P_COL_ID) == colID)
                .ToArray();
        }

        internal IEnumerable<IndexNode> Nodes(string collection, string index)
        {
            var slot = this.Collection(collection).GetCollectionIndex(index).Slot;
            foreach (var pageID in this.Pages(collection, PageType.Index))
            {
                var page = new IndexPage(this.Buffer(pageID));
                foreach (var item in page.GetUsedIndexs())
                {
                    var node = page.GetIndexNode(item);
                    if (node.Slot == slot && !node.DataBlock.IsEmpty) yield return node;
                }
            }
        }

        internal IndexNode Node(string collection, string index, BsonValue key) =>
            this.Nodes(collection, index).First(x => x.Key == key);

        /// <summary>The bytes of an index node; the key follows the links of its levels.</summary>
        internal BufferSlice NodeBytes(string index, BsonValue key) => this.Segment(this.Node(Rows, index, key).Position);

        internal static int KeyPosition(BufferSlice node) => 12 + node[1] * 2 * PageAddress.SIZE;

        /// <summary>The first data block of a row.</summary>
        internal PageAddress RowAddress(int id) => this.Node(Rows, "_id", id).DataBlock;

        internal BufferSlice RowBytes(int id) => this.Segment(this.RowAddress(id));

        /// <summary>The rows that have a block on this data page.</summary>
        internal int[] RowsOnPage(uint pageID) =>
            this.Nodes(Rows, "_id").Where(x => this.Blocks(x.DataBlock).Any(y => y.PageID == pageID)).Select(x => x.Key.AsInt32).ToArray();

        /// <summary>The addresses of all blocks of a document.</summary>
        internal IEnumerable<PageAddress> Blocks(PageAddress first)
        {
            for (var next = first; !next.IsEmpty; next = this.Segment(next).ReadPageAddress(DataBlock.P_NEXT_BLOCK)) yield return next;
        }

        /// <summary>Position of an ASCII text, such as an element name, in a block or page.</summary>
        internal static int Find(BufferSlice bytes, string text)
        {
            for (var i = 0; i <= bytes.Count - text.Length; i++)
            {
                var j = 0;
                while (j < text.Length && bytes[i + j] == text[j]) j++;
                if (j == text.Length) return i;
            }
            throw new InvalidOperationException(text + " not found");
        }

        /// <summary>The file ends before this page.</summary>
        internal void Truncate(uint pageID) => this.Bytes = this.Bytes.Take((int)pageID * PAGE_SIZE).ToArray();

        internal void Save(string filename, string password)
        {
            using var data = new MemoryStream();
            using (var factory = new StreamFactory(data, password))
            using (var stream = factory.GetStream(true, false))
            {
                stream.Position = 0;
                stream.Write(this.Bytes, 0, this.Bytes.Length);
                stream.Flush();
            }
            File.WriteAllBytes(filename, data.ToArray());
            File.Delete(FileHelper.GetLogFile(filename));
        }

        /// <summary>The plaintext pages of a file.</summary>
        internal static byte[] ReadPages(string filename, string password)
        {
            using var data = ChecksumTestFiles.Copy(File.ReadAllBytes(filename));
            using var factory = new StreamFactory(data, password);
            using var stream = factory.GetStream(false, false);
            var bytes = new byte[stream.Length];
            stream.ReadRequired(bytes, 0, bytes.Length);
            return bytes;
        }
    }
}
