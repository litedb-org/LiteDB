using System;
using System.Collections.Generic;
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
        private static readonly int[] Nothing = Array.Empty<int>();
        private static readonly int[] TheRow = { Victim };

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
            ["index link: past the end of the file"] = f => Node(f, node => node.Write(new PageAddress(1_000_000, 0), NextLink)),
            ["index link: empty slot"] = f => Node(f, node => node.Write(new PageAddress(f.Node(Rows, "_id", Victim).Position.PageID, 250), NextLink)),
            ["index link: empty"] = f => Node(f, node => node.Write(PageAddress.Empty, NextLink)),
            ["index link: data page"] = f => Node(f, node => node.Write(f.RowAddress(Victim), NextLink)),
            ["index link: other collection"] = f => Node(f, node =>
                node.Write(f.Nodes(DamagedLegacyFile.Others, "_id").First().Position, NextLink)),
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

            // documents
            ["document: unknown element type"] = f => Document(f, "name", (row, at) => row[at - 1] = 0x77),
            ["document: invalid text"] = f => Document(f, "name-", (row, at) => row[at + 2] = 0xFF),
            ["document: length past the block"] = f => Document(f, "name-", (row, at) => row.Write(100_000, at - 4)),
            ["document: negative length"] = f => Document(f, "name-", (row, at) => row.Write(-5, at - 4)),
            ["document: invalid decimal"] = f => Document(f, "price", (row, at) => row.Write(-1, at + 6 + 12)),
            ["document: size"] = f => Document(f, "_id", (row, at) => row.Write(int.MaxValue, DataBlock.P_BUFFER)),
            ["document: next block is an index page"] = f =>
                Document(f, "_id", (row, at) => row.Write(f.Node(Rows, "_id", Victim).Position, DataBlock.P_NEXT_BLOCK)),
            ["document: slot past the page"] = f =>
            {
                var address = f.RowAddress(Victim);
                f.Page(address.PageID).Write((ushort)65535, BasePage.CalcLengthAddr(address.Index));
                return TheRow;
            },

            // pages
            ["data page: type"] = f => Page(f, PageType.Data, page => page[BasePage.P_PAGE_TYPE] = (byte)PageType.Index),
            ["data page: unknown type"] = f => Page(f, PageType.Data, page => page[BasePage.P_PAGE_TYPE] = 99),
            ["data page: page ID"] = f => Page(f, PageType.Data, page => page.Write(7777u, BasePage.P_PAGE_ID)),
            ["data page: collection"] = f => Page(f, PageType.Data, page => page.Write(f.CollectionPageID(DamagedLegacyFile.Others), BasePage.P_COL_ID)),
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

        private static int[] Key(DamagedLegacyFile file, Action<BufferSlice, int> damage) =>
            Node(file, node => damage(node, DamagedLegacyFile.KeyPosition(node)));

        private static int[] Document(DamagedLegacyFile file, string near, Action<BufferSlice, int> damage)
        {
            var row = file.RowBytes(Victim);
            damage(row, DamagedLegacyFile.Find(row, near));
            return TheRow;
        }

        private static int[] Page(DamagedLegacyFile file, PageType type, Action<BufferSlice> damage)
        {
            var pageID = file.RowAddress(Victim).PageID;
            var lost = file.RowsOnPage(pageID);
            damage(file.Page(pageID));
            return lost;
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

        private static int[] Header(DamagedLegacyFile file, Action<BufferSlice> damage)
        {
            damage(file.Header);
            return Nothing;
        }
    }
}
