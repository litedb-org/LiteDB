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
        public void Report_is_added_to_a_collection_of_the_same_name()
        {
            var reader = new FakeReader();
            reader.Collections["rows"] = new[] { Row("a"), Row("A"), Row("b"), Row("B") };
            reader.Collections["_rebuild_errors"] = new[] { Row("text"), Row(1), Row(2), Row("TEXT") };
            reader.Collections["last"] = new[] { Row("a"), Row("A") };
            reader.Indexes["_rebuild_errors"] = new[] { new IndexInfo { Name = "pageID", Expression = "$.pageID", Unique = true } };

            Rebuild(reader, db =>
            {
                var rows = db.GetCollection("_rebuild_errors").FindAll().ToList();
                rows.Where(x => !x.ContainsKey("buildId")).Select(x => x["_id"].ToString()).Should().BeEquivalentTo("\"text\"", "1", "2");
                rows.Where(x => x.ContainsKey("documentId")).Select(x => x["documentId"].AsString).Should().BeEquivalentTo("A", "B", "TEXT", "A");
                rows.Should().HaveCount(3 + 4 + 1, "one row tells that the index is not unique any more");
            });
        }

        [Fact]
        public void Copy_that_compares_equal_but_is_not_identical_is_reported_with_its_content()
        {
            BsonDocument Content(BsonValue v, string s) => new BsonDocument { ["_id"] = "a", ["v"] = v, ["s"] = s };

            var reader = new FakeReader();
            reader.Collections["rows"] = new[] { Content(1, "X"), Content(1.0, "X"), Content(1, "x"), Content(1, "X") };

            Rebuild(reader, db =>
            {
                var errors = db.GetCollection("_rebuild_errors").FindAll().ToList();
                errors.Should().HaveCount(3);
                errors[0]["document"]["v"].IsDouble.Should().BeTrue();
                errors[1]["document"]["s"].AsString.Should().Be("x");
                errors[2].ContainsKey("document").Should().BeFalse();
            });
        }

        [Theory]
        [InlineData(-100)]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(64 * 1024)]
        public void Large_copy_is_reported_completely(int excess)
        {
            var empty = new BsonDocument { ["_id"] = "A", ["p"] = new byte[0] };
            var payload = new byte[RebuildDuplicates.MAX_REPORTED_SIZE + excess - BsonSerializer.Serialize(empty).Length];
            for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i / 1000);
            var copy = new BsonDocument { ["_id"] = "A", ["p"] = payload };
            BsonSerializer.Serialize(copy).Length.Should().Be(RebuildDuplicates.MAX_REPORTED_SIZE + excess);

            var reader = new FakeReader();
            reader.Collections["rows"] = new[] { Row("a"), copy };

            Rebuild(reader, db =>
            {
                var errors = db.GetCollection("_rebuild_errors").FindAll().ToList();
                var document = excess <= 0 ? errors.Single()["document"].AsDocument :
                    BsonSerializer.Deserialize(errors.OrderBy(x => x["part"].AsInt32).SelectMany(x => x["document"].AsBinary).ToArray());

                errors.Should().HaveCount(excess <= 0 ? 1 : 2).And.OnlyContain(x => excess <= 0 ? !x.ContainsKey("parts") : x["parts"] == 2);
                document["p"].AsBinary.SequenceEqual(payload).Should().BeTrue();
            });
        }

        [Fact]
        public void Ordinary_index_with_distinct_keys_stays_ordinary()
        {
            var reader = new FakeReader();
            reader.Collections["rows"] = new[] { new BsonDocument { ["_id"] = 1, ["v"] = 1 }, new BsonDocument { ["_id"] = 2, ["v"] = 2 } };
            reader.Indexes["rows"] = new[] { new IndexInfo { Name = "v", Expression = "$.v", Unique = false } };

            Rebuild(reader, db =>
            {
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 3, ["v"] = 1 });
                db.GetCollection("rows").Find("v = 1").Should().HaveCount(2);
                db.CollectionExists("_rebuild_errors").Should().BeFalse();
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Unique_index_larger_than_a_transaction_is_checked_completely(bool duplicate)
        {
            // eight keys of 900 bytes fill a page, and a transaction keeps 1,000 pages
            const int count = 12000;
            string Key(int i) => i.ToString("D6") + new string('k', 890);

            var reader = new FakeReader();
            reader.Collections["rows"] = Enumerable.Range(0, count)
                .Select(i => new BsonDocument { ["_id"] = i, ["v"] = Key(duplicate && i == count - 1 ? i - 1 : i) });
            reader.Indexes["rows"] = new[] { new IndexInfo { Name = "v", Expression = "$.v", Unique = true } };

            Rebuild(reader, db =>
            {
                db.GetCollection("$indexes").FindAll().Single(x => x["name"] == "v")["unique"].AsBoolean.Should().Be(!duplicate);
                db.GetCollection("rows").Find(Query.EQ("v", Key(count - 2))).Should().HaveCount(duplicate ? 2 : 1);
                db.GetCollection("_rebuild_errors").Count().Should().Be(duplicate ? 1 : 0);
            });
        }

        [Fact]
        public void Documents_in_any_order_and_without_id_are_checked()
        {
            var reader = new FakeReader();
            reader.Collections["rows"] = new[] { Row("m"), Row("c"), new BsonDocument(), Row("x"), Row("C"), Row("d"), Row("X"), Row("M"), Row(5), Row(5.0) };

            Rebuild(reader, db =>
            {
                db.GetCollection("rows").Count().Should().Be(6);
                db.GetCollection("_rebuild_errors").FindAll().Select(x => x["documentId"].ToString()).Should().BeEquivalentTo("\"C\"", "\"X\"", "\"M\"", "5.0");
            });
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

        private static BsonDocument Row(BsonValue id) => new BsonDocument { ["_id"] = id };

        private static void Rebuild(IFileReader reader, Action<LiteDatabase> assert)
        {
            using var file = new TempFile();

            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, Collation = new Collation("en-US/IgnoreCase") }))
            {
                var options = new RebuildOptions();
                var reportId = RebuildDuplicates.GetReportId(reader);
                engine.RebuildContent(reader, error => engine.Insert("_rebuild_errors", new[] { options.CreateReport(error) }, reportId));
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
