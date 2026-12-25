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
        public void Same_file_id_twice_gives_each_chunk_once_and_a_hint()
        {
            BsonDocument File(string id, int length) => new BsonDocument { ["_id"] = id, ["length"] = length };
            BsonDocument Chunk(int n, byte data) => new BsonDocument { ["_id"] = new BsonDocument { ["f"] = "a", ["n"] = n }, ["data"] = new[] { data } };

            var reader = new FakeReader();
            reader.Collections["_files"] = new[] { File("a", 1), File("a", 2), File("a", 1), File("A", 2) };
            reader.Collections["_chunks"] = new[] { Chunk(0, 1), Chunk(0, 2), Chunk(1, 2) };

            Rebuild(reader, db =>
            {
                db.GetCollection("_files").FindAll().Single()["length"].AsInt32.Should().Be(1);
                db.GetCollection("_chunks").FindAll().Select(x => x["data"].AsBinary[0]).Should().Equal(1, 2);

                var errors = db.GetCollection("_rebuild_errors").FindAll().ToList();
                errors.Select(x => x["message"].AsString.Contains("Check the content of the kept file")).Should().Equal(true, false, false, false);
                errors.Select(x => x.ContainsKey("document")).Should().Equal(true, false, true, true);
            });
        }

        [Fact]
        public void Chunks_without_any_stored_file_are_ordinary_documents()
        {
            var reader = new FakeReader();
            reader.Collections["_chunks"] = new[] { new BsonDocument { ["_id"] = new BsonDocument { ["f"] = "a", ["n"] = 0 } } };

            Rebuild(reader, db =>
            {
                db.GetCollection("_chunks").Count().Should().Be(1);
                db.CollectionExists("_files").Should().BeFalse();
                db.CollectionExists("_rebuild_errors").Should().BeFalse();
            });
        }

        [Fact]
        public void Index_is_left_out_if_one_imported_document_has_no_valid_key()
        {
            BsonDocument Doc(BsonValue id, BsonValue v) => new BsonDocument { ["_id"] = id, ["v"] = v, ["w"] = 1 };

            var reader = new FakeReader();
            reader.Collections["long"] = new[] { Doc(1, "a"), Doc(2, new string('x', 1100)), Doc(3, BsonValue.MinValue) };
            reader.Collections["copy"] = new[] { Doc("a", 1), Doc("A", BsonValue.MaxValue) };
            foreach (var name in reader.Collections.Keys)
            {
                reader.Indexes[name] = new[] { new IndexInfo { Name = "v", Expression = "$.v", Unique = true }, new IndexInfo { Name = "w", Expression = "$.w" } };
            }

            Rebuild(reader, db =>
            {
                string[] Indexes(string name) => db.GetCollection("$indexes").Find(x => x["collection"] == name).Select(x => x["name"].AsString).ToArray();

                db.GetCollection("long").Count().Should().Be(3);
                Indexes("long").Should().BeEquivalentTo("_id", "w");
                Indexes("copy").Should().BeEquivalentTo(new[] { "_id", "v", "w" }, "the copy that has the key was not imported");
                db.GetCollection("_rebuild_errors").Find("collection = 'long'").Single()["message"].AsString.Should().Contain("Index 'v'").And.Contain("_id 2");
            });
        }

        private static void Rebuild(BsonDocument[] docs, IndexInfo[] indexes, Action<LiteDatabase, List<string>> assert, string name = "rows")
        {
            var reader = new FakeReader();
            reader.Collections[name] = docs;
            reader.Indexes[name] = indexes;

            Rebuild(reader, db => assert(db, db.GetCollection("$indexes").FindAll().Where(x => x["collection"] == name).Select(x => x["name"].AsString).ToList()));
        }

        private static IndexInfo Index(string name, string expression) => new IndexInfo { Name = name, Expression = expression };

        [Fact]
        public void One_document_can_prevent_several_indexes()
        {
            var doc = new BsonDocument { ["_id"] = 1, ["p"] = BsonValue.MinValue, ["q"] = BsonValue.MaxValue, ["l"] = new BsonArray { 1, BsonValue.MaxValue }, ["s"] = "text" };

            // IIF throws an InvalidCastException for a text
            Rebuild(new[] { doc }, new[] { Index("p", "$.p"), Index("q", "$.q"), Index("l", "$.l[*]"), Index("i", "IIF($.s,1,2)"), Index("s", "$.s") }, (db, indexes) =>
            {
                indexes.Should().BeEquivalentTo("_id", "s");
                db.GetCollection("_rebuild_errors").Count().Should().Be(4);
            });
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void Key_of_the_maximum_length_is_accepted(int excess)
        {
            // the length counts a type and a length byte
            var doc = new BsonDocument { ["_id"] = 1, ["s"] = new string('x', 1023 - 2 + excess) };

            Rebuild(new[] { doc }, new[] { Index("s", "$.s") }, (db, indexes) => indexes.Count.Should().Be(2 - excess));
        }

        [Fact]
        public void Indexes_that_do_not_fit_into_the_page_are_left_out()
        {
            var fields = Enumerable.Range(10, 15).Select(i => "f" + i + new string('x', 600)).ToArray();

            Rebuild(new[] { new BsonDocument { ["_id"] = 1 } }, fields.Select((x, i) => Index("i" + i, "$." + x)).ToArray(), (db, indexes) =>
            {
                indexes.Count.Should().BeInRange(10, 14);
                db.GetCollection("_rebuild_errors").Count().Should().Be(16 - indexes.Count);
            });
        }

        [Theory]
        [InlineData(0)]
        [InlineData(10)]
        [InlineData(20)]
        [InlineData(30)]
        public void Space_for_an_index_is_checked_with_the_expression_that_is_stored(int excess)
        {
            // $.f[*].b is stored as MAP($.f[*]=>@.b)
            for (var i = excess; i < excess + 10; i++)
            {
                var indexes = Enumerable.Range(10, 15).Select(x => Index("i" + x, "$.f" + x + new string('x', 575 + i) + "[*].b")).ToArray();

                Rebuild(new[] { Row(1) }, indexes, (db, names) => names.Count.Should().BeInRange(10, 15));
            }
        }

        [Fact]
        public void Duplicate_outside_of_the_stored_files_has_no_hint_about_chunks()
        {
            Rebuild(new[] { new BsonDocument { ["_id"] = "a", ["v"] = 1 }, new BsonDocument { ["_id"] = "a", ["v"] = 2 } }, new IndexInfo[0], (db, _) =>
                db.GetCollection("_rebuild_errors").FindAll().Single()["message"].AsString.Should().NotContain("chunks"));
        }

        [Fact]
        public void Report_name_is_recognized_in_any_case()
        {
            Rebuild(new[] { Row("text"), Row("TEXT") }, new IndexInfo[0], (db, _) => db.GetCollection("_rebuild_errors").Count().Should().Be(2), "_Rebuild_Errors");
        }

        [Fact]
        public void Chunks_with_an_unusual_id_are_ordinary_documents()
        {
            var reader = new FakeReader();
            reader.Collections["_files"] = new[] { Row("a") };
            reader.Collections["_chunks"] = new[] { Row("a"), Row(1), Row(new BsonDocument { ["f"] = 1 }) };

            Rebuild(reader, db => db.GetCollection("_chunks").Count().Should().Be(3));
        }

        [Fact]
        public void Report_row_with_a_key_that_an_old_index_refuses_does_not_stop_the_upgrade()
        {
            var reader = new FakeReader();
            reader.Collections["_rebuild_errors"] = new[] { new BsonDocument { ["_id"] = "a", ["message"] = "old" } };
            reader.Collections["rows"] = new[] { Row(new string('a', 900)), Row(new string('A', 900)) };
            reader.Indexes["_rebuild_errors"] = new[] { Index("message", "$.message") };

            Rebuild(reader, db => db.GetCollection("_rebuild_errors").Count().Should().Be(3));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Report_is_added_to_a_collection_of_the_same_name(bool first)
        {
            var reader = new FakeReader();
            if (first) reader.Collections["_rebuild_errors"] = null;
            reader.Collections["rows"] = new[] { Row("a"), Row("A"), Row("b"), Row("B") };
            reader.Collections["_rebuild_errors"] = new[] { Row("text"), Row(1), Row(2), Row("TEXT") };
            reader.Collections["last"] = new[] { Row("a"), Row("A") };
            reader.Indexes["_rebuild_errors"] = new[] { new IndexInfo { Name = "pageID", Expression = "$.pageID", Unique = true } };

            Rebuild(reader, db =>
            {
                var rows = db.GetCollection("_rebuild_errors").FindAll().ToList();
                rows.Where(x => !x.ContainsKey("buildId")).Select(x => x["_id"].ToString()).Should().BeEquivalentTo("\"text\"", "1", "2");
                rows.Where(x => x.ContainsKey("documentId")).Select(x => x["documentId"].AsString).Should().BeEquivalentTo("A", "B", "TEXT", "A");
                rows.Should().HaveCount(3 + 4 + 1, "one row tells that the index was not created");
                db.GetCollection("$indexes").FindAll().Count(x => x["collection"] == "_rebuild_errors").Should().Be(1);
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

                if (excess > 0) errors.Select(x => x["part"].AsInt32).Should().Equal(1, 2);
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

        internal static void Rebuild(IFileReader reader, Action<LiteDatabase> assert)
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

        [Theory]
        [InlineData("Asia/Tokyo", false)]
        [InlineData("America/Los_Angeles", true)]
        public void Index_is_checked_with_the_dates_that_it_will_read(string name, bool isKept)
        {
            InZone(name, () =>
            {
                // one more day is too late in Tokyo and in UTC, but not in Los Angeles
                var date = new DateTime(9999, 12, 31, isKept ? 4 : 0, 0, 0, DateTimeKind.Utc).AddHours(isKept ? 0 : -4);
                var reader = new FakeReader();
                reader.Collections["rows"] = new[] { new BsonDocument { ["_id"] = 1, ["d"] = date } };
                reader.Indexes["rows"] = new[] { new IndexInfo { Name = "next", Expression = "DATEADD('day',1,$.d)" } };

                Rebuild(reader, db =>
                {
                    db.GetCollection("rows").Count().Should().Be(1);
                    db.GetCollection("$indexes").Find("name = 'next'").Any().Should().Be(isKept);
                });
            });
        }

        [Theory]
        [InlineData("Asia/Tokyo")]
        [InlineData("America/Los_Angeles")]
        [InlineData("UTC")]
        public void First_and_last_date_are_equal_to_themselves_in_each_time_zone(string name)
        {
            InZone(name, () =>
            {
                foreach (var date in new[] { DateTime.MinValue, DateTime.MaxValue })
                foreach (var id in new BsonValue[] { date, new BsonDocument { ["d"] = new BsonArray { date } } })
                {
                    var builder = new V7Builder();
                    var docs = new[] { "first", "second" }.Select(x => new BsonDocument { ["_id"] = id, ["name"] = x }).ToArray();
                    builder.Add("rows", docs);

                    var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

                    result["rows"].Should().ContainSingle().Which["name"].AsString.Should().Be("first");
                    result.Messages().Should().ContainSingle().Which.Should().StartWith("Duplicate _id");
                }
            });
        }

        private static void InZone(string name, Action action)
        {
            var zone = Environment.GetEnvironmentVariable("TZ");

            try
            {
                Environment.SetEnvironmentVariable("TZ", name);
                TimeZoneInfo.ClearCachedData();

                // Windows ignores the variable
                if (TimeZoneInfo.Local.Id == name) action();
            }
            finally
            {
                Environment.SetEnvironmentVariable("TZ", zone);
                TimeZoneInfo.ClearCachedData();
            }
        }

        [Fact]
        public void Index_on_the_whole_document_does_not_stop_the_upgrade()
        {
            var reader = new FakeReader();
            reader.Collections["rows"] = new[] { new BsonDocument { ["_id"] = 1, ["a"] = "x" } };
            reader.Indexes["rows"] = new[] { new IndexInfo { Name = "first", Expression = "LOWER(FIRST(KEYS($)))" }, new IndexInfo { Name = "a", Expression = "$.a" } };

            Rebuild(reader, db =>
            {
                db.GetCollection("rows").Find("a = 'x'").Should().ContainSingle();
                db.GetCollection("$indexes").Find("name = 'a'").Should().ContainSingle();
            });
        }

        internal sealed class FakeReader : IFileReader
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
