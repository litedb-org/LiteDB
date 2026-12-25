using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A vector of 1,997 values or more is stored outside its index node, in the data pages of its collection.
    /// Rebuild read the first block of each such vector as a document.
    /// </summary>
    public class RebuildExternalVector_Tests : IDisposable
    {
        private const int External = 2_000;

        private readonly DirectoryInfo _directory =
            Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "litedb-rebuildvector-" + Guid.NewGuid().ToString("n")));

        private string Filename => Path.Combine(_directory.FullName, "vectors.db");

        public void Dispose() => WindowsFileRelease.DeleteDirectory(_directory.FullName);

        [Theory]
        [InlineData(1_996, ConnectionType.Direct, null, CompactStorageMode.Legacy)] // the longest vector inside a node
        [InlineData(1_997, ConnectionType.Direct, null, CompactStorageMode.Legacy)]
        [InlineData(External, ConnectionType.Direct, null, CompactStorageMode.Auto)]
        [InlineData(External, ConnectionType.Shared, null, CompactStorageMode.Legacy)]
        [InlineData(External, ConnectionType.Direct, "secret", CompactStorageMode.Legacy)]
        [InlineData(5_000, ConnectionType.Direct, null, CompactStorageMode.Legacy)] // three blocks
        public void Rebuild_keeps_exactly_the_stored_documents(int dimensions, ConnectionType connection, string password, CompactStorageMode storage)
        {
            var settings = new ConnectionString { Filename = Filename, Connection = connection, Password = password, CompactStorage = storage };
            var expected = new Dictionary<int, BsonDocument>();

            using (var db = new LiteDatabase(settings))
            {
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("v", "$.v", new VectorIndexOptions((ushort)dimensions));
                rows.EnsureIndex("w", "$.w", new VectorIndexOptions((ushort)dimensions, VectorDistanceMetric.Euclidean));
                rows.EnsureIndex("n", "$.n");

                for (var i = 1; i <= 12; i++) rows.Insert(expected[i] = Row(i, dimensions));
                for (var i = 1; i <= 12; i += 4) { rows.Delete(i); expected.Remove(i); }
                for (var i = 2; i <= 12; i += 4) rows.Update(expected[i] = Row(i, dimensions, 100)).Should().BeTrue();
                rows.Update(expected[3] = new BsonDocument { ["_id"] = 3, ["n"] = 3 }).Should().BeTrue();
                rows.DropIndex("w").Should().BeTrue();

                db.GetCollection("plain").Insert(Enumerable.Range(1, 5).Select(i => Row(i, dimensions)));
            }

            for (var round = 0; round < 2; round++)
            {
                using var db = new LiteDatabase(settings);
                db.Rebuild();
                Verify(db, expected, dimensions);
                db.GetCollection("plain").Count().Should().Be(5);
            }

            using (var db = new LiteDatabase(settings)) Verify(db, expected, dimensions);
        }

        [Fact]
        public void Rebuild_reads_vectors_and_documents_that_are_only_in_the_log()
        {
            using var db = new LiteDatabase(Filename);
            db.Pragma("CHECKPOINT", 0);
            var expected = Fill(db);

            db.Rebuild();

            Verify(db, expected, External);
        }

        [Fact]
        public void Document_keeps_its_place_when_an_older_copy_without_index_entry_comes_first()
        {
            using (var engine = new LiteEngine(Filename))
            {
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.GetCollection("rows").EnsureIndex("v", "$.v", new VectorIndexOptions(External));
                InsertWithoutIndex(engine, "rows", new BsonDocument { ["_id"] = 1, ["n"] = -1 });
                InsertWithoutIndex(engine, "rows", new BsonDocument { ["_id"] = 50, ["n"] = 50 });
                Fill(db);
            }

            var documents = Read(out var errors);

            documents.Single(x => x["_id"] == 1)["n"].AsInt32.Should().Be(1);
            documents.Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(Enumerable.Range(1, 10).Concat(new[] { 50 }));
            errors.Select(x => x.Message).Should().HaveCount(2)
                .And.ContainSingle(x => x.Contains("Duplicated _id"))
                .And.ContainSingle(x => x.StartsWith("1 document(s) of 'rows' were recovered"));
        }

        [Theory]
        [InlineData((byte)PageType.VectorIndex)]
        [InlineData((byte)PageType.Index)]
        [InlineData((byte)PageType.Collection)]
        public void Damaged_pages_lose_no_document_and_are_reported(byte pageType)
        {
            Dictionary<int, BsonDocument> expected;
            using (var db = new LiteDatabase(Filename)) expected = Fill(db);
            Damage((PageType)pageType).Should().BeGreaterThan(0);

            var documents = Read(out var errors);

            foreach (var row in expected) documents.Should().ContainSingle(x => x["_id"] == row.Key).Which.Equals(row.Value).Should().BeTrue();
            documents.Should().HaveCount(expected.Count);
            errors.Should().NotBeEmpty();
            // Without index pages nothing confirms the documents, and the user is told so.
            errors.Any(x => x.Message.StartsWith("10 document(s) of 'rows' were recovered")).Should().Be(pageType == (byte)PageType.Index);
            errors.Should().NotContain(x => x.Message.Contains("no vector index of their size"));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void Older_copy_does_not_replace_a_document_when_the_vector_pages_are_damaged(bool collectionToo, bool validChecksum)
        {
            using (var engine = new LiteEngine(Filename))
            {
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.GetCollection("rows").EnsureIndex("v", "$.v", new VectorIndexOptions(External));
                InsertWithoutIndex(engine, "rows", new BsonDocument { ["_id"] = 1, ["n"] = -1 });
                Fill(db);
            }

            Damage(PageType.VectorIndex);
            if (collectionToo) Damage(PageType.Collection, validChecksum);

            Read(out _).Single(x => x["_id"] == 1)["n"].AsInt32.Should().Be(1);
        }

        [Theory]
        [InlineData(false, false, 7_000)]
        [InlineData(true, false, 7_000)]
        [InlineData(false, true, 7_000)]
        [InlineData(true, false, 6_976)] // shorter than an external vector
        [InlineData(true, false, 8_001)] // not a whole number of values
        [InlineData(false, true, External * sizeof(float))] // exactly as the vectors
        [InlineData(false, true, 8_028)] // as a vector, but not as those of the index
        [InlineData(true, false, 9_000)] // two blocks
        public void Outdated_vector_pages_lose_no_document(bool outdatedIndex, bool damagedIndex, int bytes)
        {
            ReplaceTwoVectors(bytes, outdatedIndex);
            if (damagedIndex) Damage(PageType.Index);

            Read(out var errors).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 4, 5, 100, 101, 102, 103, 104, 105 });
            errors.Any().Should().Be(outdatedIndex || damagedIndex);
        }

        [Fact]
        public void Document_that_equals_a_vector_for_all_outdated_pages_is_reported()
        {
            ReplaceTwoVectors(External * sizeof(float), outdatedIndex: true);

            var ids = Read(out var errors).Select(x => x["_id"].AsInt32).ToList();

            var missing = new[] { 1, 4, 5, 100, 101, 102, 103, 104, 105 }.Except(ids).Count();
            missing.Should().BeGreaterThan(0, "else this test shows nothing");
            errors.Should().ContainSingle(x => x.Message.StartsWith($"{missing} data block(s) of 'rows' were left out as vectors, because"));
        }

        /// <summary>New documents of this size take the blocks of deleted vectors, then older pages come back.</summary>
        private void ReplaceTwoVectors(int bytes, bool outdatedIndex)
        {
            using (var db = new LiteDatabase(Filename))
            {
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("v", "$.v", new VectorIndexOptions(External));
                for (var i = 1; i <= 5; i++) rows.Insert(new BsonDocument { ["_id"] = i, ["v"] = new BsonVector(Values(i, External)) });
            }

            var before = File.ReadAllBytes(Filename);

            // The new rows take the blocks of the deleted vectors.
            using (var db = new LiteDatabase(Filename))
            {
                var rows = db.GetCollection("rows");
                rows.Delete(2);
                rows.Delete(3);
                for (var i = 100; i < 106; i++) rows.Insert(Sized(i, bytes));
            }

            Restore(before, x => x == PageType.VectorIndex || outdatedIndex && (x == PageType.Index || x == PageType.Collection));
        }

        [Fact]
        public void Block_without_owner_beside_a_document_adds_no_other_error()
        {
            using (var engine = new LiteEngine(Filename))
            {
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                Fill(db);
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 60 });
                InsertWithoutIndex(engine, "rows", new BsonDocument { ["_id"] = 50 });
            }

            Read(out var errors).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(Enumerable.Range(1, 10).Concat(new[] { 50, 60 }));
            errors.Should().ContainSingle().Which.Message.Should().StartWith("1 document(s) of 'rows' were recovered");
        }

        [Theory]
        [InlineData(External, 0)]
        [InlineData(External, External + 1)]
        [InlineData(External, 5_000)]
        [InlineData(5_000, External)]
        public void Vectors_without_an_index_of_their_size_are_left_out_and_reported(int dimensions, int otherIndex)
        {
            using (var db = new LiteDatabase(Filename))
            {
                var rows = db.GetCollection("rows");
                rows.Insert(Enumerable.Range(1, 10).Select(i => Row(i, dimensions)));
                if (otherIndex > 0) rows.EnsureIndex("other", "$.other", new VectorIndexOptions((ushort)otherIndex));
            }

            var before = File.ReadAllBytes(Filename);
            using (var db = new LiteDatabase(Filename)) db.GetCollection("rows").EnsureIndex("v", "$.v", new VectorIndexOptions((ushort)dimensions));

            Restore(before, x => x == PageType.Collection);

            Read(out var errors).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(Enumerable.Range(1, 10));
            errors.Should().ContainSingle().Which.Message.Should().StartWith("10 data block(s) of 'rows' were left out as vectors");
        }

        [Fact]
        public void Document_of_the_size_of_a_vector_is_kept_and_reported_when_a_vector_node_refers_to_it()
        {
            using (var db = new LiteDatabase(Filename)) Fill(db);
            var node = PagesOf(PageType.VectorIndex).First();

            using (var engine = new LiteEngine(Filename))
            {
                engine.Insert("rows", new[] { Sized(11, External * sizeof(float)) }, BsonAutoId.Int32);

                Change(engine, "rows", snapshot =>
                {
                    var block = new IndexService(snapshot, Collation.Default, uint.MaxValue).FindAll(snapshot.CollectionPage.PK, Query.Descending).First().DataBlock;
                    var page = snapshot.GetPage<VectorIndexPage>(node);
                    var pointer = (int)typeof(VectorIndexNode).GetField("P_VECTOR_POINTER", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
                    page.Get(page.GetNodes().First().Position.Index).Write(block, pointer);
                    page.IsDirty = true;
                });
            }

            Read(out var errors).Select(x => x["_id"].AsInt32).Should().Contain(Enumerable.Range(1, 11));
            errors.Select(x => x.Message).Should().ContainSingle(x => x.StartsWith("1 document(s) of 'rows' were recovered"));
        }

        [Fact]
        public void Damaged_slot_of_an_index_page_is_reported()
        {
            using (var db = new LiteDatabase(Filename)) Fill(db);
            var index = PagesOf(PageType.Index).First();

            using (var engine = new LiteEngine(Filename))
            {
                Change(engine, "rows", snapshot =>
                {
                    var page = snapshot.GetPage<IndexPage>(index);
                    page.Buffer.Write((ushort)PAGE_SIZE, BasePage.CalcLengthAddr(page.HighestIndex));
                    page.IsDirty = true;
                });
            }

            Read(out var errors).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(Enumerable.Range(1, 10));
            errors.Select(x => x.Message).Should().ContainSingle(x => x.Contains("Invalid footer ref position"));
        }

        [Fact]
        public void Collection_without_vector_index_is_read_as_before()
        {
            using (var engine = new LiteEngine(Filename))
            {
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.GetCollection("rows").Insert(Row(1, External));
                InsertWithoutIndex(engine, "rows", new BsonDocument { ["_id"] = 50 });
            }

            Read(out var errors).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 50 });
            errors.Should().BeEmpty();
        }

        private static Dictionary<int, BsonDocument> Fill(LiteDatabase db)
        {
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("v", "$.v", new VectorIndexOptions(External));
            var expected = Enumerable.Range(1, 10).ToDictionary(i => i, i => Row(i, External));
            rows.Insert(expected.Values);
            return expected;
        }

        private static BsonDocument Row(int id, int dimensions, int offset = 0) => new BsonDocument
        {
            ["_id"] = id,
            ["n"] = id + offset,
            ["v"] = new BsonVector(Values(id + offset, dimensions)),
            ["w"] = new BsonVector(Values(id + offset + 1, dimensions)),
            ["text"] = new string((char)('a' + id), id * 1_500) // some documents need more than one page
        };

        /// <summary>A document of exactly this many bytes.</summary>
        private static BsonDocument Sized(int id, int bytes)
        {
            var document = new BsonDocument { ["_id"] = id, ["text"] = "" };
            document["text"] = new string('x', bytes - BsonSerializer.Serialize(document).Length);
            BsonSerializer.Serialize(document).Length.Should().Be(bytes);
            return document;
        }

        private static float[] Values(int seed, int dimensions)
        {
            var random = new Random(seed);
            return Enumerable.Range(0, dimensions).Select(_ => (float)random.NextDouble() - 0.5f).ToArray();
        }

        private static void Verify(LiteDatabase db, Dictionary<int, BsonDocument> expected, int dimensions)
        {
            db.GetCollectionNames().Should().NotContain("_rebuild_errors");
            var rows = db.GetCollection("rows");
            rows.FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(expected.Keys);
            rows.Count().Should().Be(expected.Count);

            foreach (var row in expected.Values)
            {
                rows.FindById(row["_id"]).Equals(row).Should().BeTrue();
                if (!row.ContainsKey("v")) continue;
                var query = rows.Query().TopKNear("$.v", row["v"].AsVector, 1);
                query.ToList().Single()["_id"].Should().Be(row["_id"]);
            }

            db.Execute("SELECT $ FROM $indexes WHERE collection = 'rows'").ToEnumerable()
                .Select(x => x["name"].AsString).Should().Contain(new[] { "_id", "v" }).And.NotContain("w");
        }

        private List<BsonDocument> Read(out List<FileReaderError> errors)
        {
            errors = new List<FileReaderError>();
            using var reader = new FileReaderV8(new EngineSettings { Filename = Filename }, errors);
            reader.Open();
            return reader.GetCollections().SelectMany(x => reader.GetDocuments(x)).ToList();
        }

        private static void InsertWithoutIndex(LiteEngine engine, string collection, BsonDocument document) =>
            Change(engine, collection, x => new DataService(x, uint.MaxValue).Insert(document));

        private static void Change(LiteEngine engine, string collection, Action<Snapshot> change)
        {
            var transaction = typeof(LiteEngine).GetMethod("AutoTransaction", BindingFlags.NonPublic | BindingFlags.Instance);
            transaction.MakeGenericMethod(typeof(bool)).Invoke(engine, new object[]
            {
                new Func<TransactionService, bool>(x =>
                {
                    change(x.CreateSnapshot(LockMode.Write, collection, true));
                    return true;
                })
            });
        }

        private IEnumerable<uint> PagesOf(PageType type)
        {
            var bytes = File.ReadAllBytes(Filename);
            return Enumerable.Range(1, bytes.Length / PAGE_SIZE - 1).Where(x => bytes[x * PAGE_SIZE + BasePage.P_PAGE_TYPE] == (byte)type).Select(x => (uint)x);
        }

        /// <summary>Puts back earlier versions of some pages, as after a checkpoint that wrote only a part of them.</summary>
        private void Restore(byte[] before, Func<PageType, bool> pages)
        {
            var bytes = File.ReadAllBytes(Filename);

            for (var page = PAGE_SIZE; page < before.Length; page += PAGE_SIZE)
            {
                if (pages((PageType)before[page + BasePage.P_PAGE_TYPE])) Buffer.BlockCopy(before, page, bytes, page, PAGE_SIZE);
            }

            File.WriteAllBytes(Filename, bytes);
        }

        /// <summary>Breaks the checksum, or else the content, of every page of this type and returns their number.</summary>
        private int Damage(PageType type, bool validChecksum = false)
        {
            var bytes = File.ReadAllBytes(Filename);
            var count = 0;

            for (var page = PAGE_SIZE; page < bytes.Length; page += PAGE_SIZE)
            {
                if (bytes[page + BasePage.P_PAGE_TYPE] != (byte)type) continue;
                bytes[page + PAGE_SIZE / 2] ^= 0xff;

                if (validChecksum)
                {
                    for (var i = PAGE_HEADER_SIZE; i < PAGE_SIZE; i++) bytes[page + i] = 0xff;
                    PageChecksum.Write(new BufferSlice(bytes, page, PAGE_SIZE));
                }

                count++;
            }

            File.WriteAllBytes(Filename, bytes);
            return count;
        }
    }
}
