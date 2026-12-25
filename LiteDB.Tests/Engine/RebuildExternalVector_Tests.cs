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

        public void Dispose() => _directory.Delete(true);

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
            documents.Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(Enumerable.Range(1, 10).Append(50));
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

        private static void InsertWithoutIndex(LiteEngine engine, string collection, BsonDocument document)
        {
            var transaction = typeof(LiteEngine).GetMethod("AutoTransaction", BindingFlags.NonPublic | BindingFlags.Instance);
            transaction.MakeGenericMethod(typeof(bool)).Invoke(engine, new object[]
            {
                new Func<TransactionService, bool>(x =>
                {
                    new DataService(x.CreateSnapshot(LockMode.Write, collection, true), uint.MaxValue).Insert(document);
                    return true;
                })
            });
        }

        /// <summary>Breaks the checksum of every page of this type and returns their number.</summary>
        private int Damage(PageType type)
        {
            var bytes = File.ReadAllBytes(Filename);
            var count = 0;

            for (var page = PAGE_SIZE; page < bytes.Length; page += PAGE_SIZE)
            {
                if (bytes[page + BasePage.P_PAGE_TYPE] != (byte)type) continue;
                bytes[page + PAGE_SIZE / 2] ^= 0xff;
                count++;
            }

            File.WriteAllBytes(Filename, bytes);
            return count;
        }
    }
}
