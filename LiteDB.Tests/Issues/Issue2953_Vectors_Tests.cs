using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using LiteDB.Vector;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Issues
{
    /// <summary>Damaged nodes of a vector index are reported like all other damage and cost no document.</summary>
    public class Issue2953_Vectors_Tests
    {
        private const int COUNT = 12;

        /// <summary>The data block, the level count and the first level: a count and its links.</summary>
        private const int LEVEL_ZERO = PageAddress.SIZE + 1;

        private static readonly int VectorOffset = VectorIndexNode.GetLength(0, out _) - 2;

        [Theory]
        [InlineData("next block", 3000)]
        [InlineData("block length", 3000)]
        [InlineData("address", 3000)]
        [InlineData("dimensions", 4)]
        [InlineData("document", 4)]
        public void A_vector_that_cannot_be_read_is_damage(string damage, int dimensions)
        {
            var bytes = Create(dimensions);
            var node = Segment(bytes, Nodes(bytes)[3]);
            var external = node.ReadPageAddress(VectorOffset + 2);
            if (damage == "next block") Segment(bytes, external).Write(PageAddress.Empty, DataBlock.P_NEXT_BLOCK);
            else if (damage == "document") node.Write(PageAddress.Empty, 0);
            else if (damage == "address") node.Write(PageAddress.Empty, VectorOffset + 2);
            else if (damage == "dimensions") node.Write((ushort)3, VectorOffset);
            else
            {
                var page = Page(bytes, external.PageID);
                var length = BasePage.CalcLengthAddr(external.Index);
                page.Write((ushort)(page.ReadUInt16(length) - 2), length);
            }
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            for (var i = 0; i < 2; i++)
            {
                using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
                Issue2953_Tests.AssertDamage(Record.Exception(() => Nearest(db, 1, dimensions)));
            }

            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(1);

            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);
            for (var id = 1; id <= COUNT; id++) Nearest(rebuilt, id, dimensions).Should().HaveCount(COUNT).And.StartWith(id);
        }

        [Theory]
        [InlineData("vector")]
        [InlineData("next block")]
        public void A_link_to_a_document_never_deletes_the_document(string link)
        {
            var bytes = Create(3000);
            var nodes = Nodes(bytes).Select(x => Segment(bytes, x)).ToArray();
            var id = Enumerable.Range(1, COUNT).ToArray();
            var damaged = Array.FindIndex(nodes, x => IdOf(bytes, x) == 4);
            var document = nodes.Single(x => IdOf(bytes, x) == 8).ReadPageAddress(0);
            if (link == "vector") nodes[damaged].Write(document, VectorOffset + 2);
            else Segment(bytes, nodes[damaged].ReadPageAddress(VectorOffset + 2)).Write(Segment(bytes, document).ReadPageAddress(DataBlock.P_NEXT_BLOCK), DataBlock.P_NEXT_BLOCK);
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);

            // The index with the damage goes away, and nothing else
            File.WriteAllBytes(file.Filename, bytes);
            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct)) db.GetCollection("a").DropIndex("v").Should().BeTrue();
            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct)) Ids(db).Should().Equal(id);

            File.WriteAllBytes(file.Filename, bytes);
            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct))
            {
                Issue2953_Tests.AssertDamage(Record.Exception(() => db.GetCollection("a").Delete(4)));
            }
            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true)) Ids(db).Should().Equal(id);

            // Neither does a search use the bytes of the document
            File.WriteAllBytes(file.Filename, bytes);
            using var searched = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
            Issue2953_Tests.AssertDamage(Record.Exception(() => Nearest(searched, 1, 3000)));
        }

        [Fact]
        public void A_damaged_graph_does_not_refuse_the_other_documents()
        {
            var bytes = Create(4);
            foreach (var node in Nodes(bytes)) Segment(bytes, node).Write(new PageAddress(1, 0), LEVEL_ZERO + 1);
            using var file = new TempFile();
            File.WriteAllBytes(file.Filename, bytes);

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
            Ids(db).Should().Equal(Enumerable.Range(1, COUNT));
            Issue2953_Tests.AssertDamage(Record.Exception(() => Nearest(db, 1, 4)));
        }

        [Fact]
        public void The_suggested_limit_covers_all_vector_indexes_of_the_collection()
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db =>
            {
                var rows = db.GetCollection("a");
                rows.EnsureIndex("v", "$.v", new VectorIndexOptions(4, VectorDistanceMetric.Euclidean));
                rows.EnsureIndex("w", "$.w", new VectorIndexOptions(6000, VectorDistanceMetric.Euclidean));
                rows.EnsureIndex("x", "$.w", new VectorIndexOptions(6000, VectorDistanceMetric.Cosine));
                rows.Insert(Enumerable.Range(1, COUNT * 3).Select(x => new BsonDocument { ["_id"] = x, ["v"] = new BsonVector(Vector(x, 4)), ["w"] = new BsonVector(Vector(x, 6000)) }));
            }, Collation.Default);
            var page = Enumerable.Range(0, bytes.Length / PAGE_SIZE).Select(x => Page(bytes, (uint)x)).Single(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Collection);
            page.Write(PageAddress.Empty, DamagedLegacyFile.Find(page, "v\0\u0001\u0004\0") + 2 + 1 + 2 + 1);
            Page(bytes, 0).Write((long)bytes.Length, EnginePragmas.P_LIMIT_SIZE);
            using var file = new TempFile();
            File.WriteAllBytes(file.Filename, bytes);

            var refused = Assert.Throws<LiteException>(() => new LiteDatabase(file.Filename)).Message;
            File.ReadAllBytes(file.Filename).Should().Equal(bytes);
            var limit = long.Parse(System.Text.RegularExpressions.Regex.Match(refused, "limit size=([0-9]+)").Groups[1].Value);

            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, IndexMigrationLimitSize = limit });
            Nearest(db, 5, 4).Should().StartWith(5);
            db.GetCollection("a").Query().TopKNear("$.w", Vector(5, 6000), 1).ToArray().Single()["_id"].AsInt32.Should().Be(5);
        }

        [Theory]
        [InlineData("root")]
        [InlineData("document")]
        [InlineData(null)]
        public void The_first_open_repairs_an_index_that_hides_documents(string damage)
        {
            var bytes = Create(4);
            var nodes = Nodes(bytes);
            var page = Enumerable.Range(0, bytes.Length / PAGE_SIZE).Select(x => Page(bytes, (uint)x)).Single(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Collection);
            // The slot, the dimensions and the metric precede the root
            var root = DamagedLegacyFile.Find(page, "\u0001v\0\u0001\u0004\0") + 3 + 1 + 2 + 1;
            nodes.Should().Contain(page.ReadPageAddress(root));
            if (damage == "root") page.Write(PageAddress.Empty, root);
            if (damage == "document") Segment(bytes, nodes[3]).Write(Segment(bytes, nodes[7]).ReadPageAddress(0), 0);
            using var file = new TempFile();
            File.WriteAllBytes(file.Filename, bytes);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct))
            {
                for (var id = 1; id <= COUNT; id++) Nearest(db, id, 4).Should().OnlyHaveUniqueItems().And.HaveCount(COUNT).And.StartWith(id);
            }

            var converted = File.ReadAllBytes(file.Filename);
            converted[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0);
            // A healthy index keeps its nodes
            if (damage == null) Contents(converted, Nodes(converted)).Should().Equal(Contents(bytes, nodes));

            // texts: an assertion on byte arrays has no native code in Native AOT
            static string[] Contents(byte[] file, PageAddress[] nodes) =>
                nodes.Select(x => Convert.ToBase64String(Segment(file, x).ToArray())).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }

        [Theory]
        [InlineData(0, "has nodes of a vector index, but no such index: it is lost")]
        [InlineData(2, "Index 'v' of collection 'a', which is not rebuilt, is damaged: Unknown index type 2")]
        [InlineData(255, "Index 'v' of collection 'a', which is not rebuilt, is damaged: Unknown index type 255")]
        public void An_index_that_is_no_longer_a_vector_index_is_reported(int type, string report)
        {
            var bytes = Create(4);
            var page = Enumerable.Range(0, bytes.Length / PAGE_SIZE).Select(x => Page(bytes, (uint)x)).Single(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Collection);
            page[DamagedLegacyFile.Find(page, "\u0001v\0$")] = (byte)type;
            bytes[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);

            Ids(db).Should().Equal(Enumerable.Range(1, COUNT));
            db.GetCollection("_rebuild_errors").FindAll().Should().ContainSingle(x => x["message"].AsString.Contains(report));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("key length")]
        [InlineData("document page")]
        [InlineData("collection number")]
        public void Vectors_can_be_keys_of_ordinary_indexes(string damage)
        {
            const int dimensions = 4;
            var bytes = Issue2953_Reports_Tests.Legacy(db =>
            {
                db.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 });
                var rows = db.GetCollection("a");
                rows.EnsureIndex("v", "$.v");
                rows.Insert(Enumerable.Range(1, COUNT).Select(x => new BsonDocument { ["_id"] = new BsonVector(Vector(x, dimensions)), ["n"] = x, ["v"] = new BsonVector(Vector(x + 50, dimensions)) }));
            }, Collation.Default);
            var pages = Enumerable.Range(0, bytes.Length / PAGE_SIZE).Select(x => Page(bytes, (uint)x)).ToArray();
            var data = pages.Last(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Data);
            if (damage == "key length")
            {
                var index = pages.Last(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Index);
                var node = Segment(bytes, new PageAddress(index.ReadUInt32(BasePage.P_PAGE_ID), index[BasePage.P_HIGHEST_INDEX]));
                node.ReadUInt16(node.Count - dimensions * 4 - 2).Should().Be(dimensions);
                node.Write((ushort)(dimensions - 1), node.Count - dimensions * 4 - 2);
            }
            // Only the primary key still leads to the documents
            else if (damage == "document page") data[BasePage.P_PAGE_TYPE] = (byte)PageType.Index;
            else if (damage == "collection number") data.Write(1u, BasePage.P_COL_ID);
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            if (damage != null)
            {
                Issue2953_Tests.AssertDamage(Record.Exception(() => { using var refused = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct); AssertRows(refused); }));
                File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(1);
            }

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: damage != null)) AssertRows(db);
            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0);

            static void AssertRows(LiteDatabase db)
            {
                var rows = db.GetCollection("a");
                rows.Count().Should().Be(COUNT);
                for (var id = 1; id <= COUNT; id++)
                {
                    rows.FindById(new BsonVector(Vector(id, dimensions)))["n"].AsInt32.Should().Be(id);
                    rows.Find(Query.EQ("v", new BsonVector(Vector(id + 50, dimensions)))).Single()["n"].AsInt32.Should().Be(id);
                }
                db.GetCollection("other").Count().Should().Be(1);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Blocks_of_external_vectors_are_no_lost_parts_of_documents(bool damaged)
        {
            var bytes = Create(5000); // three blocks each
            if (damaged) Segment(bytes, Nodes(bytes)[3]).Write(PageAddress.Empty, VectorOffset + 2);
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            var errors = Issue2953_Reports_Tests.Rebuild(file.Filename);

            if (damaged) errors.Should().NotBeEmpty().And.HaveCountLessThan(5); // only what is left of this vector
            else errors.Should().BeEmpty();
            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
            for (var id = 1; id <= COUNT; id++) Nearest(db, id, 5000).Should().HaveCount(COUNT).And.StartWith(id);
        }

        [Fact]
        public void A_vector_cannot_take_the_id_of_a_document_that_only_the_primary_key_finds()
        {
            const int dimensions = 3000;
            var content = new BsonDocument { ["_id"] = 1, ["fake"] = "" };
            content["fake"] = new string('>', dimensions * 4 - BsonSerializer.Serialize(content).Length);
            var values = new float[dimensions];
            Buffer.BlockCopy(BsonSerializer.Serialize(content), 0, values, 0, dimensions * 4);
            var bytes = Issue2953_Reports_Tests.Legacy(db =>
            {
                var rows = db.GetCollection("a");
                rows.Insert(new BsonDocument { ["_id"] = 1, ["text"] = new string('x', 8000) });
                rows.EnsureIndex("v", "$.v", new VectorIndexOptions(dimensions, VectorDistanceMetric.Euclidean));
                rows.Insert(new BsonDocument { ["_id"] = 2, ["v"] = new BsonVector(values) });
            }, Collation.Default);
            // The scan does not find document 1, and nothing confirms the vector
            var page = Enumerable.Range(0, bytes.Length / PAGE_SIZE).Select(x => Page(bytes, (uint)x)).First(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Data);
            page[BasePage.P_PAGE_TYPE] = 77;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            Issue2953_Reports_Tests.Rebuild(file.Filename).Should().NotBeEmpty();

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
            Ids(db).Should().Equal(1, 2);
            db.GetCollection("a").FindById(1).ContainsKey("text").Should().BeTrue();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_repeated_link_does_not_stop_a_delete(bool toItself)
        {
            var bytes = Create(4);
            var address = Nodes(bytes).First(x => Segment(bytes, x)[LEVEL_ZERO] < VectorIndexNode.MaxNeighborsPerLevel);
            var node = Segment(bytes, address);
            var count = node[LEVEL_ZERO]++;
            node.Write(toItself ? address : node.ReadPageAddress(LEVEL_ZERO + 1), LEVEL_ZERO + 1 + count * PageAddress.SIZE);
            using var file = new TempFile();
            File.WriteAllBytes(file.Filename, bytes);

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
            var rows = db.GetCollection("a");
            for (var id = 1; id < COUNT; id++)
            {
                rows.Delete(id).Should().BeTrue();
                Nearest(db, COUNT, 4).Should().HaveCount(COUNT - id).And.StartWith(COUNT);
            }
        }

        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        public void A_root_that_links_to_itself_first_can_be_deleted(int links)
        {
            const int documents = 5; // few enough to leave space for more links
            var bytes = Create(4, documents);
            var page = Enumerable.Range(0, bytes.Length / PAGE_SIZE).Select(x => Page(bytes, (uint)x)).Single(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Collection);
            var root = page.ReadPageAddress(DamagedLegacyFile.Find(page, "\u0001v\0\u0001\u0004\0") + 3 + 1 + 2 + 1);
            var node = Segment(bytes, root);
            (node[LEVEL_ZERO] + links).Should().BeLessThanOrEqualTo(VectorIndexNode.MaxNeighborsPerLevel);
            for (var link = 0; link < links; link++)
            {
                var count = node[LEVEL_ZERO]++;
                for (var i = count; i > 0; i--) node.Write(node.ReadPageAddress(LEVEL_ZERO + 1 + (i - 1) * PageAddress.SIZE), LEVEL_ZERO + 1 + i * PageAddress.SIZE);
                node.Write(root, LEVEL_ZERO + 1);
            }
            using var file = new TempFile();
            File.WriteAllBytes(file.Filename, bytes);

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
            var id = IdOf(bytes, node);
            db.GetCollection("a").Delete(id).Should().BeTrue();
            Nearest(db, id == 1 ? 2 : 1, 4).Should().HaveCount(documents - 1);
        }

        private static int[] Ids(LiteDatabase db) => db.GetCollection("a").FindAll().Select(x => x["_id"].AsInt32).OrderBy(x => x).ToArray();

        /// <summary>The document of a vector node starts with its length and the _id.</summary>
        private static int IdOf(byte[] bytes, BufferSlice node) => Segment(bytes, node.ReadPageAddress(0)).ReadInt32(DataBlock.P_BUFFER + 4 + 5);

        private static int[] Nearest(LiteDatabase db, int id, int dimensions) => db.GetCollection("a").Query()
            .TopKNear("$.v", Vector(id, dimensions), COUNT).ToArray().Select(x => x["_id"].AsInt32).ToArray();

        private static float[] Vector(int id, int dimensions) => Enumerable.Range(0, dimensions).Select(x => (float)((id * 31 + x * 7) % 97)).ToArray();

        private static byte[] Create(int dimensions, int count = COUNT) => Issue2953_Reports_Tests.Legacy(db =>
        {
            var rows = db.GetCollection("a");
            rows.EnsureIndex("v", "$.v", new VectorIndexOptions((ushort)dimensions, VectorDistanceMetric.Euclidean));
            rows.Insert(Enumerable.Range(1, count).Select(x => new BsonDocument { ["_id"] = x, ["v"] = new BsonVector(Vector(x, dimensions)) }));
        }, Collation.Default);

        private static BufferSlice Page(byte[] bytes, uint pageID) => new BufferSlice(bytes, (int)pageID * PAGE_SIZE, PAGE_SIZE);

        private static BufferSlice Segment(byte[] bytes, PageAddress address)
        {
            var page = Page(bytes, address.PageID);
            return page.Slice(page.ReadUInt16(BasePage.CalcPositionAddr(address.Index)), page.ReadUInt16(BasePage.CalcLengthAddr(address.Index)));
        }

        private static PageAddress[] Nodes(byte[] bytes) => Enumerable.Range(0, bytes.Length / PAGE_SIZE)
            .Where(x => Page(bytes, (uint)x)[BasePage.P_PAGE_TYPE] == (byte)PageType.VectorIndex)
            .SelectMany(x => Enumerable.Range(0, Page(bytes, (uint)x)[BasePage.P_HIGHEST_INDEX] + 1).Select(i => new PageAddress((uint)x, (byte)i)))
            .ToArray();
    }
}
