using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Duplicate handling of RebuildContent with contents that the 4.1.4 files of Issue2823_Tests do not hold.
    /// </summary>
    public class Issue2823_Rebuild_Tests
    {
        [Fact]
        public void Many_duplicates_across_safepoints_balance_with_the_source()
        {
            const int count = 6000;
            var reader = new FakeReader();
            var payload = new string('p', 1500);
            reader.Collections["rows"] = Enumerable.Range(0, count)
                .SelectMany(i => new[] { "Key" + i, "KEY" + i }.Take(i % 3 == 0 ? 2 : 1).Select((id, copy) => new BsonDocument { ["_id"] = id, ["copy"] = copy, ["value"] = i, ["p"] = payload }));
            reader.Indexes["rows"] = new[] { new IndexInfo { Collection = "rows", Name = "value", Expression = "$.value", Unique = true } };

            Rebuild(reader, db =>
            {
                var rows = db.GetCollection("rows");
                rows.FindAll().Should().HaveCount(count).And.OnlyContain(x => x["copy"] == 0);
                rows.Find("value >= 0").Should().HaveCount(count);
                rows.Find("value = 5999").Single()["_id"].AsString.Should().Be("Key5999");
                rows.Invoking(x => x.Insert(new BsonDocument { ["_id"] = "new", ["value"] = 5 })).Should().Throw<LiteException>();

                var errors = db.GetCollection("_rebuild_errors").FindAll().ToList();
                errors.Select(x => x["_id"].AsInt32).Should().Equal(Enumerable.Range(1, count / 3));
                errors.Should().OnlyContain(x => x["document"]["copy"] == 1 && x["document"]["p"] == payload);
            });
        }

        [Fact]
        public void Reported_document_stays_readable_at_any_accepted_nesting_depth()
        {
            BsonDocument Nested(string id, int depth)
            {
                BsonValue value = id;
                for (var i = 1; i < depth; i++) value = i % 2 == 0 ? new BsonArray { value } : (BsonValue)new BsonDocument { ["d"] = value };
                return new BsonDocument { ["_id"] = id, ["d"] = value };
            }

            var reader = new FakeReader();
            reader.Collections["rows"] = new[] { Nested("a", 1), Nested("A", 5), Nested("b", 1), Nested("B", 100), Nested("c", 1), Nested("C", 101), Nested("d", 1), Nested("D", 250) };

            Rebuild(reader, db =>
            {
                var errors = db.GetCollection("_rebuild_errors").FindAll().ToDictionary(x => x["documentId"].AsString, x => x["document"]);
                errors.Should().HaveCount(4);
                errors["A"].ToString().Should().Be(Nested("A", 5).ToString());
                errors["B"].ToString().Should().Be(Nested("B", 100).ToString());
                BsonSerializer.Deserialize(errors["C"].AsBinary).ToString().Should().Be(Nested("C", 101).ToString());
                BsonSerializer.Deserialize(errors["D"].AsBinary).ToString().Should().Be(Nested("D", 250).ToString());
            });
        }

        [Fact]
        public void Chunks_follow_the_kept_file_whatever_the_order_of_the_collections()
        {
            BsonDocument Chunk(string file, int n) => new BsonDocument { ["_id"] = new BsonDocument { ["f"] = file, ["n"] = n }, ["data"] = new byte[] { (byte)file[0], (byte)n } };

            var reader = new FakeReader();
            reader.Collections["_chunks"] = new[] { Chunk("B", 0), Chunk("b", 0), Chunk("B", 1), Chunk("orphan", 0) };
            reader.Collections["_files"] = new[] { new BsonDocument { ["_id"] = "b" }, new BsonDocument { ["_id"] = "B" } };

            Rebuild(reader, db =>
            {
                db.GetCollection("_files").FindAll().Single()["_id"].AsString.Should().Be("b");
                db.GetCollection("_chunks").FindAll().Select(x => x["_id"]["f"].AsString).Should().BeEquivalentTo("b", "orphan");
                db.GetCollection("_rebuild_errors").Find("collection = '_chunks'").Select(x => x["documentId"]["n"].AsInt32).Should().BeEquivalentTo(new[] { 0, 1 });
            });
        }

        [Fact]
        public void New_report_rows_follow_an_existing_report()
        {
            var reader = new FakeReader();
            reader.Collections["rows"] = new[] { new BsonDocument { ["_id"] = "a" }, new BsonDocument { ["_id"] = "A" } };
            reader.Collections["_rebuild_errors"] = new[] { new BsonDocument { ["_id"] = 1, ["old"] = true }, new BsonDocument { ["_id"] = 7, ["old"] = true } };

            Rebuild(reader, db => db.GetCollection("_rebuild_errors").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 7, 8));
        }

        [Fact]
        public void Failure_of_the_report_fails_the_rebuild()
        {
            var reader = new FakeReader();
            reader.Collections["rows"] = new[] { new BsonDocument { ["_id"] = "a" }, new BsonDocument { ["_id"] = "A" } };

            using var file = new TempFile();
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });

            engine.Invoking(x => x.RebuildContent(reader, _ => throw new IOException("report"))).Should().Throw<IOException>().WithMessage("report");
        }

        [Fact]
        public void Without_a_report_a_duplicate_still_fails()
        {
            var reader = new FakeReader();
            reader.Collections["rows"] = new[] { new BsonDocument { ["_id"] = "a" }, new BsonDocument { ["_id"] = "A" } };

            using var file = new TempFile();
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });

            engine.Invoking(x => x.RebuildContent(reader)).Should().Throw<LiteException>()
                .Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
        }

        private static void Rebuild(IFileReader reader, Action<LiteDatabase> assert)
        {
            using var file = new TempFile();

            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, Collation = new Collation("en-US/IgnoreCase") }))
            {
                var options = new RebuildOptions();
                engine.RebuildContent(reader, error => engine.Insert("_rebuild_errors", new[] { options.CreateReport(error) }, BsonAutoId.Int32));
            }

            using var db = new LiteDatabase(file.Filename);
            assert(db);
        }

        private sealed class FakeReader : IFileReader
        {
            public Dictionary<string, IEnumerable<BsonDocument>> Collections { get; } = new Dictionary<string, IEnumerable<BsonDocument>>();
            public Dictionary<string, IndexInfo[]> Indexes { get; } = new Dictionary<string, IndexInfo[]>();

            public void Open() { }
            public IDictionary<string, BsonValue> GetPragmas() => new Dictionary<string, BsonValue>();
            public IEnumerable<string> GetCollections() => this.Collections.Keys;
            public IEnumerable<IndexInfo> GetIndexes(string name) => this.Indexes.TryGetValue(name, out var indexes) ? indexes : new IndexInfo[0];
            public IEnumerable<BsonDocument> GetDocuments(string collection) => this.Collections[collection];
            public void Dispose() { }
        }
    }
}
