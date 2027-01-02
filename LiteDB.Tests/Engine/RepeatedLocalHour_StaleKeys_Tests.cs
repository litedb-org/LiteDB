using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Internals;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>Wrong keys that an older engine left are corrected when the file is opened.</summary>
    public partial class RepeatedLocalHour_Tests
    {
        /// <summary>
        /// EnsureIndex of 5.0.21 itself stored dates of a repeated hour under a key one hour off: later in Vienna, earlier
        /// in Moscow. The first Moscow case is not one it wrote, but guards the other direction. The _id of these
        /// documents gives no other reason to compare the keys with the document.
        /// </summary>
        [Theory]
        [InlineData("Europe/Vienna", "2020-10-25T00:30:00Z", 1, false)]
        [InlineData("Europe/Vienna", "2020-10-25T00:30:00Z", 1, true)]
        [InlineData("Europe/Moscow", "2014-10-25T21:30:00Z", 1, true)]
        [InlineData("Europe/Moscow", "2014-10-25T22:30:00Z", -1, true)]
        public void Opening_an_older_file_repairs_date_keys_that_the_old_engine_shifted(string zone, string document, int shift, bool unique)
        {
            using var local = new LocalZone(zone);
            var right = DateTime.Parse(document, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
            var wrong = right.AddHours(shift);
            foreach (var id in new BsonValue[] { ObjectId.NewObjectId(), "text", Guid.NewGuid() })
            {
                using var file = new TempFile();
                using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, CompactStorage = CompactStorageMode.Legacy }))
                {
                    engine.EnsureIndex("rows", "t", BsonExpression.Create("$.t"), unique);
                    engine.Insert("rows", new[] { new BsonDocument { ["_id"] = id, ["t"] = wrong } }, BsonAutoId.ObjectId);
                    // new document bytes, old index key
                    IndexMigrationStaleKeys_Tests.RewriteDocument(engine, "rows", id, new BsonDocument { ["_id"] = id, ["t"] = right });
                    engine.Checkpoint();
                }
                MakeFileOfVersion5(file.Filename, null);

                using var db = new LiteDatabase(file.Filename);
                var rows = db.GetCollection("rows");
                CountByIndex(rows, "t", "$.t = @0", right).Should().Be(1);
                CountByIndex(rows, "t", "$.t = @0", wrong).Should().Be(0);
                rows.Insert(new BsonDocument { ["t"] = wrong });
                rows.Count().Should().Be(2);
            }
        }

        /// <summary>
        /// A number key of another type needs a new node, and then every key of the document is generated again. Local
        /// time cannot name this date in Moscow.
        /// </summary>
        [Fact]
        public void Replacing_a_stale_number_key_keeps_the_date_key_next_to_it()
        {
            using var local = new LocalZone("Europe/Moscow");
            var instant = new DateTime(2014, 10, 25, 22, 30, 0, DateTimeKind.Utc);
            BsonDocument Document(BsonValue number) => new BsonDocument { ["_id"] = 1, ["t"] = instant, ["n"] = number };

            using var file = new TempFile();
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, CompactStorage = CompactStorageMode.Legacy }))
            {
                engine.EnsureIndex("rows", "t", BsonExpression.Create("$.t"), true);
                engine.EnsureIndex("rows", "n", BsonExpression.Create("$.n"), false);
                engine.Insert("rows", new[] { Document(19.99) }, BsonAutoId.ObjectId);
                IndexMigrationStaleKeys_Tests.RewriteDocument(engine, "rows", 1, Document(19.99m));
                engine.Checkpoint();
            }
            MakeFileOfVersion5(file.Filename, null);

            using var db = new LiteDatabase(file.Filename);
            var rows = db.GetCollection("rows");
            CountByIndex(rows, "n", "$.n = @0", 19.99m).Should().Be(1);
            CountByIndex(rows, "t", "$.t = @0", instant).Should().Be(1);
        }

        /// <summary>A stored null key has the size of the MinValue that the document holds now, but no release accepts MinValue as a key: the document is damaged.</summary>
        [Fact]
        public void Opening_an_older_file_refuses_an_invalid_key_of_the_same_size()
        {
            using var file = new TempFile();
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, CompactStorage = CompactStorageMode.Legacy }))
            {
                engine.EnsureIndex("rows", "t", BsonExpression.Create("$.t"), false);
                engine.Insert("rows", new[] { new BsonDocument { ["_id"] = 1, ["t"] = BsonValue.Null } }, BsonAutoId.ObjectId);
                IndexMigrationStaleKeys_Tests.RewriteDocument(engine, "rows", 1, new BsonDocument { ["_id"] = 1, ["t"] = BsonValue.MinValue });
                engine.Checkpoint();
            }
            MakeFileOfVersion5(file.Filename, null);

            Action open = () => new LiteDatabase(file.Filename).Dispose();

            var error = open.Should().Throw<LiteException>().WithMessage("document at * has * in an indexed field").Which;
            error.ErrorCode.Should().Be(LiteException.INVALID_DATAFILE_STATE);
        }

        /// <summary>One document needs a corrected date key, others need new nodes, and one needs both.</summary>
        [Fact]
        public void Opening_an_older_file_corrects_and_replaces_keys_of_one_collection()
        {
            using var local = new LocalZone("Europe/Vienna");
            var right = new DateTime(2020, 10, 25, 0, 30, 0, DateTimeKind.Utc);
            BsonDocument Document(int id, DateTime date, BsonValue number) => new BsonDocument { ["_id"] = id, ["t"] = date, ["n"] = number };
            var expected = new[] { Document(1, right, 1), Document(2, right.AddDays(1), 19.99m), Document(3, right.AddDays(2), 20.99m) };

            using var file = new TempFile();
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, CompactStorage = CompactStorageMode.Legacy }))
            {
                engine.EnsureIndex("rows", "t", BsonExpression.Create("$.t"), true);
                engine.EnsureIndex("rows", "n", BsonExpression.Create("$.n"), false);
                engine.Insert("rows", new[]
                {
                    Document(1, right.AddHours(1), 1), Document(2, right.AddDays(1), 19.99), Document(3, right.AddDays(2).AddHours(1), 20.99)
                }, BsonAutoId.ObjectId);
                foreach (var document in expected) IndexMigrationStaleKeys_Tests.RewriteDocument(engine, "rows", document["_id"], document);
                engine.Checkpoint();
            }
            MakeFileOfVersion5(file.Filename, null);

            using var db = new LiteDatabase(file.Filename);
            var rows = db.GetCollection("rows");
            foreach (var document in expected)
            {
                FindByIndex(rows, "t", "$.t = @0", document["t"]).Should().Equal(document["_id"].AsInt32);
                FindByIndex(rows, "n", "$.n = @0", document["n"]).Should().Equal(document["_id"].AsInt32);
            }
            FindByIndex(rows, "t", "$.t = @0", right.AddHours(1)).Should().BeEmpty();
        }

        /// <summary>
        /// The keys of DateTime.MinValue and MaxValue carry the offset of the zone that wrote them. In another zone they
        /// must be corrected, and shifted dates always, even if LIMIT_SIZE leaves no room.
        /// </summary>
        [Theory]
        [InlineData("Europe/Vienna", "Europe/Vienna", false)]
        [InlineData("Europe/Vienna", "Europe/Vienna", true)]
        [InlineData("Europe/Vienna", "UTC", false)]
        [InlineData("Europe/Vienna", "UTC", true)]
        [InlineData("America/New_York", "UTC", false)]
        [InlineData("America/New_York", "UTC", true)]
        public void Opening_an_older_file_corrects_date_keys_without_extra_space(string written, string opened, bool textId)
        {
            const int count = 2000;
            var shifted = new DateTime(2020, 10, 25, 0, 30, 0, DateTimeKind.Utc);
            BsonValue Id(int i) => textId ? new BsonValue("k" + i) : new BsonValue(i);
            BsonDocument Document(int i, DateTime last) => new BsonDocument
            {
                ["_id"] = Id(i),
                ["t"] = i == 0 ? last : i % 2 == 0 ? DateTime.MaxValue : DateTime.MinValue,
                ["document"] = new BsonDocument { ["t"] = i == 0 ? last : new DateTime(2020, 7, 1) },
                ["array"] = new BsonArray { i == 0 ? last : new DateTime(2020, 7, 1), i }
            };

            using var file = new TempFile();
            using (new LocalZone(written))
            {
                using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, CompactStorage = CompactStorageMode.Legacy }))
                {
                    foreach (var name in new[] { "t", "document", "array" }) engine.EnsureIndex("rows", name, BsonExpression.Create("$." + name), false);
                    engine.Insert("rows", Enumerable.Range(0, count).Select(i => Document(i, shifted.AddHours(1))), BsonAutoId.ObjectId);
                    IndexMigrationStaleKeys_Tests.RewriteDocument(engine, "rows", Id(0), Document(0, shifted));
                    engine.Checkpoint();
                    engine.Pragma(Pragmas.LIMIT_SIZE, new FileInfo(file.Filename).Length);
                }
                MakeFileOfVersion5(file.Filename, null);
            }

            using (new LocalZone(opened))
            using (var db = new LiteDatabase(file.Filename))
            {
                var rows = db.GetCollection("rows");
                int Count(string condition, DateTime value) => CountByIndex(rows, condition.Substring(2, condition.IndexOf(' ') - 2), condition, value);

                Count("$.t = @0", shifted).Should().Be(1);
                Count("$.t = @0", shifted.AddHours(1)).Should().Be(0);
                Count("$.document = {t:@0}", shifted).Should().Be(1);
                Count("$.document = {t:@0}", shifted.AddHours(1)).Should().Be(0);
                Count("$.array = [@0, 0]", shifted).Should().Be(1);
                Count("$.array = [@0, 0]", shifted.AddHours(1)).Should().Be(0);
                Count("$.t > @0", shifted).Should().Be(count / 2 - 1);
                Count("$.t < @0", shifted).Should().Be(count / 2);
                if (opened != "UTC") return; // elsewhere these two are never found

                Count("$.t = @0", DateTime.MaxValue).Should().Be(count / 2 - 1);
                Count("$.t = @0", DateTime.MinValue).Should().Be(count / 2);
            }
        }

        /// <summary>
        /// The first open of a 6.0 prerelease file computes the keys of expressions again, also from compact documents.
        /// Read as local time, this date would come back one hour earlier.
        /// </summary>
        [Theory]
        [InlineData("Legacy")]
        [InlineData("Auto")]
        public void Opening_a_prerelease_file_repairs_date_keys_of_an_expression(string storage)
        {
            using var local = new LocalZone("Europe/Moscow");
            var right = new DateTime(2014, 10, 25, 22, 30, 0, DateTimeKind.Utc);
            var wrong = right.AddHours(-1);
            BsonDocument Document(int id, DateTime date) => new BsonDocument
            {
                ["_id"] = id, ["a long field name that a compact document does not repeat"] = id, ["another long field name"] = "x", ["t"] = date
            };

            using var file = new TempFile();
            using (var engine = new LiteEngine(new EngineSettings
                { Filename = file.Filename, CompactStorage = (CompactStorageMode)Enum.Parse(typeof(CompactStorageMode), storage) }))
            {
                engine.EnsureIndex("rows", "date", BsonExpression.Create("COALESCE($.t, $.u)"), true);
                engine.Insert("rows", Enumerable.Range(1, 20).Select(x => Document(x, wrong.AddDays(x - 1))), BsonAutoId.Int32);
                OrderedIndexFixtures.ReplaceDocument(engine, "rows", Document(1, right));
                engine.Checkpoint();
            }
            OrderedIndexFixtures.ContainsCompactDocument(File.ReadAllBytes(file.Filename)).Should().Be(storage == "Auto");
            OrderedIndexFixtures.SetRevision(file.Filename, null, EnginePragmas.INDEX_ORDERED_VERSION);

            using var db = new LiteDatabase(file.Filename);
            var rows = db.GetCollection("rows");
            CountByIndex(rows, "date", "COALESCE($.t, $.u) = @0", right).Should().Be(1);
            CountByIndex(rows, "date", "COALESCE($.t, $.u) = @0", wrong).Should().Be(0);
            rows.Insert(Document(21, wrong));
            rows.Count().Should().Be(21);
        }

        /// <summary>A 6.0 prerelease took the hour from the date as the caller passed it, so a UTC date had the key of its UTC hour.</summary>
        [Fact]
        public void Opening_a_prerelease_file_repairs_the_hours_of_UTC_dates()
        {
            var date = new DateTime(2020, 7, 1, 12, 0, 0, DateTimeKind.Utc);
            using var file = new TempFile();
            using (new LocalZone("UTC"))
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename }))
            {
                engine.EnsureIndex("rows", "hour", BsonExpression.Create("HOUR($.t)"), false);
                engine.Insert("rows", new[] { new BsonDocument { ["_id"] = 1, ["t"] = date } }, BsonAutoId.Int32);
                engine.Checkpoint();
            }
            OrderedIndexFixtures.SetRevision(file.Filename, null, EnginePragmas.INDEX_ORDERED_VERSION);

            using var local = new LocalZone("Europe/Vienna");
            using var db = new LiteDatabase(file.Filename);
            var rows = db.GetCollection("rows");
            CountByIndex(rows, "hour", "HOUR($.t) = @0", 14).Should().Be(1);
            CountByIndex(rows, "hour", "HOUR($.t) = @0", 12).Should().Be(0);
        }

        private static int CountByIndex(ILiteCollection<BsonDocument> rows, string index, string condition, BsonValue value)
        {
            var query = rows.Query().Where(BsonExpression.Create(condition, value));
            query.GetPlan()["index"]["name"].AsString.Should().Be(index);
            return query.Count();
        }
    }
}
