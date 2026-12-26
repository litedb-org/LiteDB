using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using static LiteDB.Constants;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// One damaged field each. Every entry changes the file and returns the rows that no longer have a readable document.
    /// </summary>
    internal static class Issue2953_Damages
    {
        private const int Victim = 23;
        private const int BigRow = 10; // has a second data block
        private static readonly int[] Nothing = Array.Empty<int>();
        private static readonly int[] TheRow = { Victim };

        // A read-only open scans without the index order, and uses neither the free space nor these fields
        internal static readonly string[] HarmlessToRead =
        {
            "index key: invalid text", "index key: invalid text in a secondary index", "index node: slot without index",
            "index node: slot of another index", "index node: slot of the primary key", "primary key node: slot of another index",
            "expression index node: slot of another index",
            "document's index nodes: loop", "document's index nodes: data page", "secondary index link: data page",
            "index page: type", "index page: page ID", "index page: other collection", "index page: no collection",
            "index page: page format", "collection page: index expression", "document link: another document",
            "node link: another document", "collection page: end of a secondary index"
        };

        internal static readonly Dictionary<string, Func<DamagedLegacyFile, int[]>> All = new Dictionary<string, Func<DamagedLegacyFile, int[]>>
        {
            // index nodes
            ["index key: unknown type"] = f => Key(f, (node, key) => node[key] = 0x3F),
            ["index key: type without value"] = f => Key(f, (node, key) => node[key] = (byte)BsonType.Document),
            ["index key: ends of the index"] = f => Key(f, (node, key) => node[key] = (byte)BsonType.MaxValue),
            ["index key: length past the node"] = f => Key(f, (node, key) => { node[key] = (byte)BsonType.String; node[key + 1] = 255; }),
            ["index key: invalid text"] = f =>
            {
                var node = f.NodeBytes("name", Name);
                node[DamagedLegacyFile.KeyPosition(node) + 3] = 0xFF;
                return Nothing;
            },
            ["index key: invalid text in a secondary index"] = f =>
            {
                var node = f.NodeBytes("upper", Name.ToUpperInvariant());
                node[DamagedLegacyFile.KeyPosition(node) + 3] = 0xC3;
                return Nothing;
            },
            ["index key: invalid decimal"] = f =>
            {
                var node = f.NodeBytes("_id", Victim);
                var key = DamagedLegacyFile.KeyPosition(node);
                node[key] = (byte)BsonType.Decimal;
                return Nothing;
            },
            ["index node: no levels"] = f => Node(f, node => node[1] = 0),
            ["index node: too many levels"] = f => Node(f, node => node[1] = 255),
            ["index node: slot without index"] = f =>
            {
                f.NodeBytes("name", Name)[0] = 200;
                return Nothing;
            },
            ["index node: slot of another index"] = f => Slot(f, "name", Name, "group"),
            ["index node: slot of the primary key"] = f => Slot(f, "group", DamagedLegacyFile.Row(Victim)["group"], "_id"),
            ["primary key node: slot of another index"] = f => Slot(f, "_id", Victim, "name"),
            ["expression index node: slot of another index"] = f => Slot(f, "upper", Name.ToUpperInvariant(), "name"),
            ["index link: past the end of the file"] = f => Node(f, node => node.Write(new PageAddress(1_000_000, 0), NextLink)),
            ["index link: empty slot"] = f => Node(f, node => node.Write(new PageAddress(f.Node(Rows, "_id", Victim).Position.PageID, 250), NextLink)),
            ["index link: empty"] = f => Node(f, node => node.Write(PageAddress.Empty, NextLink)),
            ["index link: data page"] = f => Node(f, node => node.Write(f.RowAddress(Victim), NextLink)),
            ["index link: other collection"] = f => Node(f, node =>
                node.Write(f.Nodes(DamagedLegacyFile.Others, "_id").First().Position, NextLink)),
            ["index link: skips nodes"] = f => Node(f, node => node.Write(f.Node(Rows, "_id", Victim + 7).Position, NextLink)),
            ["index link: skips to the end"] = f => Node(f, node => node.Write(f.Collection(Rows).PK.Tail, NextLink)),
            ["index link: back to the start"] = f => Node(f, node => node.Write(f.Collection(Rows).PK.Head, NextLink)),
            ["index link: start skips nodes"] = f =>
            {
                f.Segment(f.Collection(Rows).PK.Head).Write(f.Node(Rows, "_id", Victim).Position, NextLink);
                return Nothing;
            },
            ["index link: start leads to the end"] = f =>
            {
                f.Segment(f.Collection(Rows).PK.Head).Write(f.Collection(Rows).PK.Tail, NextLink);
                return Nothing;
            },
            ["index link: nodes behind the end"] = f =>
            {
                // As the first releases of 5.0 write it on a newer .NET version
                var index = f.Collection(Rows).PK;
                f.Segment(index.Tail).Write(f.Segment(index.Head).ReadPageAddress(NextLink), NextLink);
                f.Segment(index.Head).Write(index.Tail, NextLink);
                f.Segment(index.Tail).Write(index.Head, NextLink - PageAddress.SIZE);
                return Nothing;
            },
            ["index link: loop"] = f => Node(f, node => node.Write(f.Node(Rows, "_id", Victim).Position, NextLink)),
            ["document's index nodes: loop"] = f => Node(f, node => node.Write(f.Node(Rows, "_id", Victim).Position, 7)),
            ["document's index nodes: data page"] = f => Node(f, node => node.Write(f.RowAddress(Victim), 7)),
            ["secondary index link: data page"] = f =>
            {
                f.NodeBytes("name", Name).Write(f.RowAddress(Victim), NextLink);
                return Nothing;
            },
            ["document link: index page"] = f => Node(f, node => node.Write(f.Node(Rows, "_id", Victim).Position, 2)),
            ["document link: other collection"] = f => Node(f, node =>
                node.Write(f.Nodes(DamagedLegacyFile.Others, "_id").First().DataBlock, 2)),

            ["document link: another document"] = f => Node(f, node => node.Write(f.RowAddress(Victim + 1), 2)),

            ["index end: slot"] = f =>
            {
                f.Segment(f.Collection(Rows).GetCollectionIndex("_id").Tail)[0] = 4;
                return Nothing;
            },
            ["node link: another document"] = f => Node(f, node => node.Write(f.Node(Rows, "name", DamagedLegacyFile.Row(Victim + 1)["name"]).Position, 7)),


            // documents
            ["document: unknown element type"] = f => Document(f, "name", (row, at) => row[at - 1] = 0x77),
            ["document: invalid text"] = f => Document(f, "name-", (row, at) => row[at + 2] = 0xFF),
            ["document: length past the block"] = f => Document(f, "name-", (row, at) => row.Write(100_000, at - 4)),
            ["document: negative length"] = f => Document(f, "name-", (row, at) => row.Write(-5, at - 4)),
            ["document: invalid decimal"] = f => Document(f, "price", (row, at) => row.Write(-1, at + 6 + 12)),
            ["document: size"] = f => Document(f, "_id", (row, at) => row.Write(int.MaxValue, DataBlock.P_BUFFER)),
            ["document: next block is an index page"] = f =>
            {
                // The document ends before this link
                f.RowBytes(Victim).Write(f.Node(Rows, "_id", Victim).Position, DataBlock.P_NEXT_BLOCK);
                return Nothing;
            },
            ["second block: page type"] = f => SecondBlock(f, page => page[BasePage.P_PAGE_TYPE] = (byte)PageType.Index),
            ["second block: page ID"] = f => SecondBlock(f, page => page.Write(7777u, BasePage.P_PAGE_ID)),
            ["second block: no collection"] = f => SecondBlock(f, page => page.Write(888_888u, BasePage.P_COL_ID)),
            ["second block: item count"] = f => SecondBlock(f, page => page[BasePage.P_ITEMS_COUNT] = 0),
            ["second block: extend flag"] = f =>
            {
                f.Segment(f.Blocks(f.RowAddress(BigRow)).ElementAt(1))[DataBlock.P_EXTEND] = 0;
                return Nothing;
            },
            ["second block: link to another document"] = f =>
            {
                // That block is intact and in use, so the text of this document must not come from it
                f.RowBytes(BigRow).Write(f.Blocks(f.RowAddress(BigRow + 10)).ElementAt(1), DataBlock.P_NEXT_BLOCK);
                f.Segment(f.Blocks(f.RowAddress(BigRow + 10)).ElementAt(1))[DataBlock.P_EXTEND] = 0;
                f.Segment(f.Blocks(f.RowAddress(BigRow + 10)).ElementAt(1)).Write(300, DataBlock.P_BUFFER);
                return new[] { BigRow, BigRow + 10 };
            },
            ["document: slot past the page"] = f =>
            {
                var address = f.RowAddress(Victim);
                f.Page(address.PageID).Write((ushort)65535, BasePage.CalcLengthAddr(address.Index));
                return TheRow;
            },

            // pages
            ["data page: type"] = f => DataPage(f, page => page[BasePage.P_PAGE_TYPE] = (byte)PageType.Index),
            ["data page: unknown type"] = f => DataPage(f, page => page[BasePage.P_PAGE_TYPE] = 99),
            ["data page: page ID"] = f => DataPage(f, page => page.Write(7777u, BasePage.P_PAGE_ID)),
            ["data page: collection"] = f => DataPage(f, page => page.Write(f.CollectionPageID(DamagedLegacyFile.Others), BasePage.P_COL_ID)),
            ["data page: item count"] = f => DataPage(f, page => page[BasePage.P_ITEMS_COUNT] = 0),
            ["data page: highest slot"] = f => DataPage(f, page => page[BasePage.P_HIGHEST_INDEX] = 0),
            ["index page: type"] = f => IndexPage(f, page => page[BasePage.P_PAGE_TYPE] = (byte)PageType.Data),
            ["index page: page ID"] = f => IndexPage(f, page => page.Write(7777u, BasePage.P_PAGE_ID)),
            ["index page: other collection"] = f => IndexPage(f, page => page.Write(f.CollectionPageID(DamagedLegacyFile.Others), BasePage.P_COL_ID)),
            ["index page: no collection"] = f => IndexPage(f, page => page.Write(888_888u, BasePage.P_COL_ID)),
            ["primary key page: other collection"] = f => PrimaryKeyPage(f, f.CollectionPageID(DamagedLegacyFile.Others)),
            ["primary key page: no collection"] = f => PrimaryKeyPage(f, 888_888),
            ["index page: page format"] = f => IndexPage(f, page => page[BasePage.P_PAGE_FORMAT] = 0x10),
            ["collection page: index name"] = f => Collection(f, "name", (page, at) => page[at] = 0xFF),
            ["collection page: index expression"] = f => Collection(f, "UPPER", (page, at) => page[at] = (byte)'('),
            ["collection page: no primary key"] = f => Collection(f, "_id", (page, at) => page[at] = (byte)'x'),

            ["collection page: type of the primary key"] = f => Collection(f, "_id", (page, at) => page[at - 1] = 1),
            ["collection page: no index"] = f =>
            {
                f.Page(f.CollectionPageID(Rows))[96] = 0;
                return Nothing;
            },
            ["collection page: start of the primary key"] = f => IndexEnd(f, "_id", index => index.Head),
            ["collection page: end of the primary key"] = f => IndexEnd(f, "_id", index => index.Tail),
            ["collection page: end of a secondary index"] = f => IndexEnd(f, "name", index => index.Tail),

            // the file header
            ["header: page type"] = f => Header(f, header => header[BasePage.P_PAGE_TYPE] = (byte)PageType.Data),
            ["header: page ID"] = f => Header(f, header => header.Write(3u, BasePage.P_PAGE_ID)),
            ["header: last page too low"] = f => Header(f, header => header.Write(4u, HeaderPage.P_LAST_PAGE_ID)),
            ["header: last page too high, and an index key"] = f =>
            {
                // Alone it is harmless: the pages in between are never read
                f.Header.Write(f.PageCount + 5000, HeaderPage.P_LAST_PAGE_ID);
                return Key(f, (node, key) => node[key] = 0x3F);
            },
            ["header: collection list"] = f => Header(f, header => header[HeaderPage.P_COLLECTIONS + 4] = 0x77),
            ["header: collection list length"] = f => Header(f, header => header.Write(-1, HeaderPage.P_COLLECTIONS)),
            ["header: collection list without length"] = f => Header(f, header => header.Write(0, HeaderPage.P_COLLECTIONS)),
            ["header: collection list with an Int64"] = f => Header(f, header => header[HeaderPage.P_COLLECTIONS + 4] = 0x12),
            ["header: collection list with a Double"] = f => Header(f, header => header[HeaderPage.P_COLLECTIONS + 4] = 0x01),
            ["header: collection list with a name twice"] = f => CollectionList(f, new[] { "rows", "ROWS" },
                f.CollectionPageID(Rows), f.CollectionPageID(DamagedLegacyFile.Others)),
            ["header: collection list with a page twice"] = f => CollectionList(f, new[] { "rows", "others" },
                f.CollectionPageID(Rows), f.CollectionPageID(Rows)),
            ["header: checkpoint"] = f => Header(f, header => header.Write(-1, EnginePragmas.P_CHECKPOINT)),
            ["header: timeout"] = f => Header(f, header => header.Write(-1, EnginePragmas.P_TIMEOUT)),
            ["header: timeout past every lock"] = f => Header(f, header => header.Write(int.MaxValue, EnginePragmas.P_TIMEOUT)),
            ["header: size limit"] = f => Header(f, header => header.Write(5L, EnginePragmas.P_LIMIT_SIZE)),
            ["header: negative size limit"] = f => Header(f, header => header.Write(-5L, EnginePragmas.P_LIMIT_SIZE)),
            ["header: two kinds of sort options"] = f => Header(f, header =>
                header.Write((int)(CompareOptions.Ordinal | CompareOptions.IgnoreCase), EnginePragmas.P_COLLATION_SORT)),
            ["header: collection page: none"] = f => Header(f, header => header.Write(-1,
                HeaderPage.P_COLLECTIONS + DamagedLegacyFile.Find(header.Slice(HeaderPage.P_COLLECTIONS, 200), Rows) + Rows.Length + 1)),
            ["header: collection page"] = f => Header(f, header => header.Write(9_999_999,
                HeaderPage.P_COLLECTIONS + DamagedLegacyFile.Find(header.Slice(HeaderPage.P_COLLECTIONS, 200), Rows) + Rows.Length + 1)),
            ["header: sort options"] = f => Header(f, header => header.Write(0x00400000, EnginePragmas.P_COLLATION_SORT)),
            ["header: locale"] = f => Header(f, header => header.Write(-1, EnginePragmas.P_COLLATION_LCID)),
        };

        private const string Rows = DamagedLegacyFile.Rows;
        private const int NextLink = 17; // the next node of level 0
        private static string Name => "name-" + Victim.ToString("D3");

        private static int[] Node(DamagedLegacyFile file, Action<BufferSlice> damage)
        {
            damage(file.NodeBytes("_id", Victim));
            return Nothing;
        }

        private static int[] Slot(DamagedLegacyFile file, string index, BsonValue key, string other)
        {
            file.NodeBytes(index, key)[0] = file.Collection(Rows).GetCollectionIndex(other).Slot;
            return Nothing;
        }

        private static int[] Key(DamagedLegacyFile file, Action<BufferSlice, int> damage) =>
            Node(file, node => damage(node, DamagedLegacyFile.KeyPosition(node)));

        private static int[] Document(DamagedLegacyFile file, string near, Action<BufferSlice, int> damage)
        {
            var row = file.RowBytes(Victim);
            damage(row, DamagedLegacyFile.Find(row, near));
            return TheRow;
        }

        private static int[] DataPage(DamagedLegacyFile file, Action<BufferSlice> damage)
        {
            // The primary key still leads to every document
            damage(file.Page(file.RowAddress(Victim).PageID));
            return Nothing;
        }

        private static int[] SecondBlock(DamagedLegacyFile file, Action<BufferSlice> damage)
        {
            damage(file.Page(file.Blocks(file.RowAddress(BigRow)).ElementAt(1).PageID));
            return Nothing;
        }

        private static int[] IndexEnd(DamagedLegacyFile file, string name, Func<CollectionIndex, PageAddress> end)
        {
            // Its address in the collection page becomes the one of a node inside of the index
            var page = file.Page(file.CollectionPageID(Rows));
            var address = end(file.Collection(Rows).GetCollectionIndex(name));
            var node = file.Nodes(Rows, name).ElementAt(30).Position;
            var position = DamagedLegacyFile.Find(page, name);
            while (page.ReadPageAddress(position) != address) position++;
            page.Write(node, position);
            if (end(file.Collection(Rows).GetCollectionIndex(name)) != node) throw new InvalidOperationException("wrong field");
            return Nothing;
        }

        private static int[] IndexPage(DamagedLegacyFile file, Action<BufferSlice> damage)
        {
            damage(file.Page(file.Node(Rows, "upper", Name.ToUpperInvariant()).Position.PageID));
            return Nothing;
        }

        private static int[] PrimaryKeyPage(DamagedLegacyFile file, uint colID)
        {
            file.Page(file.Node(Rows, "_id", Victim).Position.PageID).Write(colID, BasePage.P_COL_ID);
            return Nothing;
        }

        private static int[] Collection(DamagedLegacyFile file, string text, Action<BufferSlice, int> damage)
        {
            var page = file.Page(file.CollectionPageID(Rows));
            damage(page, DamagedLegacyFile.Find(page, text));
            return Nothing;
        }

        private static int[] CollectionList(DamagedLegacyFile file, string[] names, params uint[] pages)
        {
            var area = file.Header.Slice(HeaderPage.P_COLLECTIONS, HeaderPage.COLLECTIONS_SIZE);
            area.Clear();
            var position = 4;
            for (var i = 0; i < names.Length; i++)
            {
                area[position++] = 0x10; // Int32
                foreach (var letter in names[i]) area[position++] = (byte)letter;
                position++;
                area.Write(pages[i], position);
                position += 4;
            }
            area.Write(position + 1, 0);
            return Nothing;
        }

        private static int[] Header(DamagedLegacyFile file, Action<BufferSlice> damage)
        {
            damage(file.Header);
            return Nothing;
        }
    }
}
