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
    /// <summary>
    /// A zone with summer time repeats a local hour every autumn, some zones repeated one when their offset changed, and
    /// dates near both ends of the range have no local time at all. Stored dates and their index keys must survive every
    /// path that reads a file and writes it again, in every zone.
    /// </summary>
    [Collection(LocalZoneCollection.Collection)]
    public class RepeatedLocalHour_Tests
    {
        private const string Password = "zone-password";

        public static readonly string[] Zones = { "UTC", "Europe/Vienna", "Europe/Moscow", "America/New_York", "Australia/Lord_Howe" };

        /// <summary>Every 30 minutes around the changes of the zones above, and close to both ends of the range. In order, no value twice.</summary>
        private static readonly DateTime[] _instants = new[]
            {
                new DateTime(1, 1, 1, 0, 30, 0),
                new DateTime(2014, 10, 25, 20, 0, 0), // Moscow moves from UTC+4 to UTC+3
                new DateTime(2020, 3, 8, 5, 0, 0),    // New York, spring
                new DateTime(2020, 3, 28, 23, 0, 0),  // Vienna, spring
                new DateTime(2020, 4, 4, 13, 0, 0),   // Lord Howe repeats 30 minutes
                new DateTime(2020, 10, 24, 22, 30, 0), // Vienna, autumn
                new DateTime(2020, 11, 1, 4, 0, 0),   // New York, autumn
                new DateTime(9999, 12, 31, 18, 0, 0)
            }
            .SelectMany(start => Enumerable.Range(0, 12).Select(i => DateTime.SpecifyKind(start.AddMinutes(30 * i), DateTimeKind.Utc)))
            .ToArray();

        public static IEnumerable<object[]> ZoneAndMode() =>
            from zone in Zones
            from mode in new[] { (null, ConnectionType.Direct), (Password, ConnectionType.Direct), (null, ConnectionType.Shared), (Password, ConnectionType.Shared) }
            where zone == "Europe/Vienna" || mode == (null, ConnectionType.Direct)
            select new object[] { zone, mode.Item1, mode.Item2 };

        public static IEnumerable<object[]> ZoneNames() => Zones.Select(x => new object[] { x });

        [Theory]
        [MemberData(nameof(ZoneAndMode))]
        public void Rebuild_keeps_every_instant_and_index_key(string zone, string password, ConnectionType connection)
        {
            using var local = new LocalZone(zone);
            using var file = new TempFile();
            var settings = new ConnectionString { Filename = file.Filename, Password = password, Connection = connection };
            Fill(settings);

            using (var db = new LiteDatabase(settings))
            {
                db.Rebuild();
                AssertIntact(db);
                db.Rebuild();
                AssertIntact(db);
            }

            using var reopened = new LiteDatabase(settings);
            AssertIntact(reopened);
        }

        [Theory]
        [MemberData(nameof(ZoneAndMode))]
        public void Auto_rebuild_keeps_every_instant_and_index_key(string zone, string password, ConnectionType connection)
        {
            using var local = new LocalZone(zone);
            using var file = new TempFile();
            var settings = new ConnectionString { Filename = file.Filename, Password = password, Connection = connection, AutoRebuild = true };
            Fill(settings);
            IndexMigrationFixtures.Rewrite(file.Filename, password, header => header[HeaderPage.P_INVALID_DATAFILE_STATE] = 1);

            using (var db = new LiteDatabase(settings))
            {
                AssertIntact(db);
            }

            File.Exists(FileHelper.GetSuffixFile(file.Filename, "-backup", false)).Should().BeTrue("the file was rebuilt");
        }

        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Rebuild_of_compact_documents_keeps_every_instant(string zone)
        {
            using var local = new LocalZone(zone);
            using var file = new TempFile();
            var settings = new ConnectionString { Filename = file.Filename, CompactStorage = CompactStorageMode.Auto };
            Fill(settings);

            using var db = new LiteDatabase(settings);
            db.Rebuild();
            AssertIntact(db);
            db.Checkpoint();
            CompactDocuments(file.Filename).Should().BeGreaterThan(_instants.Length / 2);
            db.Rebuild(new RebuildOptions { CompactStorage = CompactStorageMode.Legacy });
            AssertIntact(db);
            db.Checkpoint();
            CompactDocuments(file.Filename).Should().Be(0);
        }

        private static int CompactDocuments(string filename)
        {
            using var stream = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bytes = new byte[stream.Length];
            stream.ReadRequired(bytes, 0, bytes.Length);
            var magic = BitConverter.GetBytes(CompactDocumentWriter.Magic);
            return Enumerable.Range(0, bytes.Length - 4).Count(i => bytes[i] == magic[0] && bytes[i + 1] == magic[1] && bytes[i + 2] == magic[2] && bytes[i + 3] == magic[3]);
        }

        /// <summary>The ordinary open of a 5.x file sorts its indexes again, and reads the documents to check or renew their keys.</summary>
        [Theory]
        [MemberData(nameof(ZoneAndMode))]
        public void Opening_an_older_file_keeps_every_index_key(string zone, string password, ConnectionType connection)
        {
            using var local = new LocalZone(zone);
            using var file = new TempFile();
            var settings = new ConnectionString { Filename = file.Filename, Password = password, Connection = connection, CompactStorage = CompactStorageMode.Legacy };

            foreach (var utcDate in new[] { true, false })
            {
                Fill(settings);
                using (var db = new LiteDatabase(settings)) db.UtcDate = utcDate;
                MakeFileOfVersion5(file.Filename, password);

                for (var open = 0; open < 2; open++)
                {
                    using var db = new LiteDatabase(settings);
                    AssertIntact(db);
                }

                File.Delete(file.Filename);
            }
        }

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
                rows.Query().Where(BsonExpression.Create("$.t = @0", new BsonValue(right))).Count().Should().Be(1);
                rows.Query().Where(BsonExpression.Create("$.t = @0", new BsonValue(wrong))).Count().Should().Be(0);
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
            rows.Query().Where(BsonExpression.Create("$.n = @0", new BsonValue(19.99m))).Count().Should().Be(1);
            rows.Query().Where(BsonExpression.Create("$.t = @0", new BsonValue(instant))).Count().Should().Be(1);
        }

        /// <summary>A stored null key has the size of the MinValue that the document holds now, but MinValue is no valid key.</summary>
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

            open.Should().Throw<LiteException>().WithMessage("*Invalid key while migrating*");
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
                int Count(string condition, DateTime value) => rows.Query().Where(BsonExpression.Create(condition, new BsonValue(value))).Count();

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

        [Theory]
        [InlineData("UTC", null)]
        [InlineData("Europe/Vienna", null)]
        [InlineData("Europe/Vienna", Password)]
        [InlineData("Europe/Moscow", null)]
        [InlineData("America/New_York", null)]
        [InlineData("Australia/Lord_Howe", null)]
        public void Upgrade_from_v4_keeps_every_instant(string zone, string password)
        {
            using var local = new LocalZone(zone);

            foreach (var instant in _instants.Concat(new[] { DateTime.MinValue, DateTime.MaxValue }))
            {
                using var file = new TempFile();
                var source = V4File(instant, password);
                File.WriteAllBytes(file.Filename, source);
                var settings = new ConnectionString { Filename = file.Filename, Password = password, Upgrade = true };

                for (var open = 0; open < 2; open++)
                {
                    using var db = new LiteDatabase(settings);
                    db.UtcDate.Should().BeTrue("files of v4 are upgraded with this setting");
                    db.GetCollection("_files").FindAll().Single()["uploadDate"].AsDateTime.Should().Be(instant);
                }

                var backup = FileHelper.GetSuffixFile(file.Filename, "-backup", false);
                File.ReadAllBytes(backup).Should().Equal(source, "the source is kept byte for byte");
                File.Delete(backup);
            }
        }

        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void New_index_finds_every_instant(string zone)
        {
            using var local = new LocalZone(zone);
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(_instants.Select(Row));

            rows.EnsureIndex("t", "$.t", true);
            rows.EnsureIndex("multi", "$.list[*].t");

            foreach (var instant in _instants)
            {
                rows.Find(BsonExpression.Create("$.t = @0", new BsonValue(instant))).Should().ContainSingle();
                rows.Find(BsonExpression.Create("$.list[*].t ANY = @0", new BsonValue(instant))).Should().ContainSingle();
            }
        }

        /// <summary>Only the hour that summer time repeats: .NET marks its first pass, so the default local dates keep it too.</summary>
        [Theory]
        [InlineData("Europe/Vienna")]
        [InlineData("America/New_York")]
        [InlineData("Australia/Lord_Howe")]
        public void Reading_and_writing_a_document_back_keeps_a_repeated_hour(string zone)
        {
            using var local = new LocalZone(zone);
            using var db = new LiteDatabase(":memory:");
            var instants = _instants.Where(x => x.Year == 2020).ToArray();
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("t", "$.t", true);
            rows.Insert(instants.Select(Row));

            foreach (var row in rows.FindAll().ToList())
            {
                row["t"].AsDateTime.Kind.Should().Be(DateTimeKind.Local);
                rows.Update(row).Should().BeTrue();
            }

            db.UtcDate = true;
            rows.FindAll().Select(x => x["t"].AsDateTime).Should().Equal(instants);
            foreach (var instant in instants) rows.Find(Query.EQ("$.t", instant)).Should().ContainSingle();
        }

        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Order_by_sorts_by_instant(string zone)
        {
            using var local = new LocalZone(zone);
            using var db = new LiteDatabase(":memory:") { UtcDate = true };
            var rows = db.GetCollection("rows");
            var pad = new string('x', 900);
            const int copies = 25;
            rows.Insert(Enumerable.Range(0, copies).SelectMany(n => Enumerable.Reverse(_instants).Select(x => new BsonDocument { ["t"] = x, ["n"] = n, ["pad"] = pad })));
            var expected = _instants.SelectMany(x => Enumerable.Repeat(x, copies)).ToArray();

            rows.Query().OrderBy("$.t").ToEnumerable().Select(x => x["t"].AsDateTime).Should().Equal(expected);
            HasSpilled(db).Should().BeFalse("dates alone fit into memory");
            rows.Query().OrderBy("{t:$.t, pad:$.pad}").ToEnumerable().Select(x => x["t"].AsDateTime).Should().Equal(expected);
            HasSpilled(db).Should().BeTrue("several containers were written and merged");
            rows.Query().OrderBy("$.t").ThenBy("$.pad").ToEnumerable().Select(x => x["t"].AsDateTime).Should().Equal(expected);
        }

        /// <summary>
        /// Merging spilled containers compares keys that were written and read again. Local time went wrong there for
        /// scalar dates with UtcDate, and for dates in documents without it. Without UtcDate the documents themselves carry
        /// local dates, which cannot name the hour that Moscow repeated in 2014.
        /// </summary>
        [Theory]
        [InlineData("Europe/Moscow", "2014-10-25T20:00:00Z", "$.t", true, 70000)]
        [InlineData("Europe/Vienna", "2020-10-24T23:00:00Z", "$.t", false, 70000)]
        [InlineData("Europe/Moscow", "2014-10-25T20:00:00Z", "{t:$.t, pad:$.pad}", true, 4000)]
        [InlineData("Europe/Vienna", "2020-10-24T23:00:00Z", "{t:$.t, pad:$.pad}", false, 4000)]
        public void Order_by_merges_spilled_keys_by_instant(string zone, string start, string key, bool utcDate, int count)
        {
            using var local = new LocalZone(zone);
            using var db = new LiteDatabase(":memory:") { UtcDate = utcDate };
            var rows = db.GetCollection("rows");
            var first = DateTime.Parse(start, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
            var pad = count < 10000 ? new string('x', 900) : "";
            rows.Insert(Enumerable.Range(0, count).Select(i => new BsonDocument { ["_id"] = i, ["t"] = first.AddMinutes(30 * (7 - i % 8)), ["pad"] = pad }));

            var sorted = rows.Query().OrderBy(key).ToEnumerable().Select(x => 7 - x["_id"].AsInt32 % 8).ToArray();

            HasSpilled(db).Should().BeTrue();
            sorted.Should().HaveCount(count).And.BeInAscendingOrder();
        }

        private static bool HasSpilled(LiteDatabase db)
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic;
            var engine = typeof(LiteDatabase).GetField("_engine", any).GetValue(db);
            return ((SortDisk)typeof(LiteEngine).GetField("_sortDisk", any).GetValue(engine)).HasSpilled;
        }

        /// <summary>Computed keys depend on local time, before and after. Reading UTC dates for them would change their meaning.</summary>
        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Computed_index_keeps_local_time(string zone)
        {
            using var local = new LocalZone(zone);
            using var file = new TempFile();
            int[][] expected;
            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, CompactStorage = CompactStorageMode.Legacy }))
            {
                var rows = db.GetCollection("rows");
                rows.Insert(_instants.Where(x => x.Year == 2020).Select(Row));
                expected = Enumerable.Range(0, 24).Select(h => rows.Find("HOUR($.t) = " + h).Select(x => x["_id"].AsInt32).ToArray()).ToArray();
                expected.Sum(x => x.Length).Should().Be(rows.Count());

                rows.EnsureIndex("hour", "HOUR($.t)");
                AssertHours(rows, expected);
                db.Rebuild();
                AssertHours(rows, expected);
            }

            MakeFileOfVersion5(file.Filename, null);
            using var migrated = new LiteDatabase(file.Filename);
            AssertHours(migrated.GetCollection("rows"), expected);
        }

        private static void AssertHours(ILiteCollection<BsonDocument> rows, int[][] expected)
        {
            for (var h = 0; h < 24; h++)
            {
                rows.Query().Where("HOUR($.t) = " + h).GetPlan()["index"]["name"].AsString.Should().Be("hour");
                rows.Find("HOUR($.t) = " + h).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(expected[h]);
            }
        }

        /// <summary>
        /// An expression reads UTC dates only if that cannot change its keys. Every expression of the second list does
        /// change them, which shows that the comparison can fail.
        /// </summary>
        [Fact]
        public void Only_expressions_with_the_same_keys_for_utc_and_local_dates_read_utc()
        {
            using var local = new LocalZone("Europe/Vienna");
            var stored = BsonSerializer.Serialize(Row(new DateTime(2020, 7, 1, 22, 30, 0, DateTimeKind.Utc), 7));
            string Keys(string source, bool utcDate)
            {
                var keys = BsonExpression.Create(source).GetIndexKeys(BsonSerializer.Deserialize(stored, utcDate), Collation.Binary);
                return JsonSerializer.Serialize(new BsonArray(keys));
            }

            foreach (var source in _indexes.Select(x => x.Expression).Concat(new[]
            {
                "$", "$.list[0].t", "$.list[-1]", "MAP($.list[*] => @.t)", "MAP($.list[*] => {x:@.t})", "FILTER($.list[*] => @.t = $.t)",
                "IIF($.t > $.array[0], $.t, $.nested.t)", "IIF($.t = $.nested.t AND $._id > 1, $.t, 1)", "MAX($.list[*].t)", "FIRST($.array[*])",
                "[$.t, $._id]", "ITEMS($.array)", "DISTINCT($.array[*])", "$.t = $.nested.t", "$.t BETWEEN $.t AND $.nested.t", "COUNT($.array[*])",
                "{n:LENGTH($.array), t:$.t}", "IIF(IS_NULL($.t), 1, $.t)", "DATETIME($.t)", "DATETIME('2020-01-01T10:00:00')", "TO_UTC($.t)",
                "BOOLEAN($.t)", "LOWER($.t)", "$.t * 2", "[ABS($._id), $.t]", "$.list[IS_DATETIME(@.t)].t", "LENGTH($.t)",
                "['a' LIKE 'A%', $.t]", "IIF($.t LIKE '2%', 1, $.t)", "$.t = $.nested.t OR $._id > 100"
            }))
            {
                IndexDateKind.IsIrrelevant(BsonExpression.Create(source)).Should().BeTrue(source);
                Keys(source, true).Should().Be(Keys(source, false), source);
            }

            foreach (var source in new[]
            {
                "HOUR($.t)", "DAY($.t)", "MAP($.list[*] => HOUR(@.t))", "$.list[HOUR(@.t) = 0].t", "{h:HOUR($.t)}", "COALESCE(HOUR($.t), 1)",
                "IIF(HOUR($.t) = 0, $.t, 1)", "HOUR(MAX($.array[*]))",
                "IIF($._id = 1, 1, HOUR($.t))", "IIF($._id = 7, HOUR($.t), 1)", "$._id > 0 AND HOUR($.t) = 0", "HOUR($.t) = 0 OR $._id = 1"
            })
            {
                IndexDateKind.IsIrrelevant(BsonExpression.Create(source)).Should().BeFalse(source);
                Keys(source, true).Should().NotBe(Keys(source, false), source);
            }

            foreach (var source in new[] { "STRING($.t)", "DATEADD('h', 1, $.t)", "TO_LOCAL($.t)", "'' + $.t", "JSON(STRING($.t))" })
            {
                IndexDateKind.IsIrrelevant(BsonExpression.Create(source)).Should().BeFalse(source);
            }
        }

        /// <summary>Keys of v4 can be whole documents and arrays. The date is one that local time cannot name in Moscow.</summary>
        [Fact]
        public void Legacy_document_and_array_keys_keep_every_instant()
        {
            using var local = new LocalZone("Europe/Moscow");

            foreach (var instant in new[] { "2014-10-25T21:30:00Z", "2014-10-25T22:30:00Z" }.Select(x => DateTime.Parse(x, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal)))
            {
                var document = BsonSerializer.Serialize(new BsonDocument { ["0"] = instant });
                var fromDocument = new ByteReader(new[] { (byte)BsonType.Document }.Concat(document).ToArray()).ReadBsonValue(0);
                var fromArray = new ByteReader(new[] { (byte)BsonType.Array }.Concat(document).ToArray()).ReadBsonValue(0);

                fromDocument["0"].AsDateTime.ToUniversalTime().Should().Be(instant);
                fromArray[0].AsDateTime.ToUniversalTime().Should().Be(instant);
            }
        }

        [Fact]
        public void New_unique_index_names_the_exact_duplicate_near_the_start_of_the_range()
        {
            using var local = new LocalZone("America/New_York");
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            var instant = new DateTime(1, 1, 1, 0, 30, 0, DateTimeKind.Utc);
            rows.Insert(new[] { new BsonDocument { ["t"] = instant }, new BsonDocument { ["t"] = instant } });

            Action create = () => rows.EnsureIndex("t", "$.t", true);

            create.Should().Throw<LiteException>().WithMessage("*0001-01-01T00:30:00*");
        }

        /// <summary>#2357: two local times can become one instant. The error of a new unique index has to say so.</summary>
        [Fact]
        public void New_unique_index_explains_a_collision_around_a_daylight_saving_change()
        {
            using var local = new LocalZone("Europe/Vienna");
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["t"] = new DateTime(2020, 3, 29, 2, 30, 0) });
            rows.Insert(new BsonDocument { ["t"] = new DateTime(2020, 3, 29, 3, 30, 0) });

            Action create = () => rows.EnsureIndex("t", "$.t", true);

            create.Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INDEX_DUPLICATE_KEY).WithMessage("*daylight saving*");
            rows.Count().Should().Be(2);
            db.Execute("SELECT $ FROM $indexes WHERE collection = 'rows'").ToEnumerable().Should().ContainSingle("only _id is left");
        }

        /// <summary>The documents keep these two in every zone.</summary>
        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Rebuild_keeps_minimum_and_maximum(string zone)
        {
            using var local = new LocalZone(zone);
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("t", "$.t", true);
            rows.Insert(new[] { DateTime.MinValue, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), DateTime.MaxValue }.Select(Row));

            for (var rebuild = 0; rebuild < 2; rebuild++)
            {
                rows.FindById(0)["t"].AsDateTime.Should().Be(DateTime.MinValue);
                rows.FindById(2)["t"].AsDateTime.Should().Be(DateTime.MaxValue);
                rows.Query().OrderBy("$.t").ToEnumerable().Select(x => x["_id"].AsInt32).Should().Equal(0, 1, 2);
                db.Rebuild();
            }
        }

        [Fact]
        public void Truncate_keeps_kind_milliseconds_and_the_mark_of_a_repeated_hour()
        {
            using var local = new LocalZone("Europe/Vienna");
            foreach (var hour in new[] { 0, 1 })
            {
                var utc = new DateTime(2020, 10, 25, hour, 30, 0, 123, DateTimeKind.Utc);
                var truncated = utc.AddTicks(4567).ToLocalTime().Truncate();
                truncated.Kind.Should().Be(DateTimeKind.Local);
                truncated.ToUniversalTime().Should().Be(utc);
            }
            foreach (var kind in new[] { DateTimeKind.Utc, DateTimeKind.Local, DateTimeKind.Unspecified })
            {
                var truncated = new DateTime(2020, 1, 2, 3, 4, 5, 678, kind).AddTicks(9999).Truncate();
                truncated.Should().Be(new DateTime(2020, 1, 2, 3, 4, 5, 678, kind));
                truncated.Kind.Should().Be(kind);
            }
            DateTime.MaxValue.Truncate().Should().Be(DateTime.MaxValue);
            DateTime.MinValue.Truncate().Should().Be(DateTime.MinValue);
        }

        private static BsonDocument Row(DateTime instant, int i) => new BsonDocument
        {
            ["_id"] = i,
            ["t"] = instant,
            ["nested"] = new BsonDocument { ["t"] = instant, ["n"] = i },
            ["list"] = new BsonArray { new BsonDocument { ["t"] = instant, ["n"] = 1 }, new BsonDocument { ["t"] = "other", ["n"] = 0 } },
            ["array"] = new BsonArray { instant },
            ["document"] = new BsonDocument { ["t"] = instant },
            // names that make the compact format worth it
            ["a_long_member_name_for_the_compact_format"] = instant,
            ["another_long_member_name_for_the_compact_format"] = i
        };

        /// <summary>Index name, unique, expression, and the condition that finds a row with the instant @0.</summary>
        private static readonly (string Name, bool Unique, string Expression, string Condition)[] _indexes =
        {
            ("t", false, "$.t", "$.t = @0"),
            ("uniq", true, "$.nested.t", "$.nested.t = @0"),
            ("multi", false, "$.list[*].t", "$.list[*].t ANY = @0"),
            ("array", true, "$.array", "$.array = [@0]"),
            ("document", true, "$.document", "$.document = {t:@0}"),
            // these pass the date on, so they must not lose it either
            ("coalesce", true, "COALESCE($.missing, $.t)", "COALESCE($.missing, $.t) = @0"),
            ("built", true, "{t:$.t}", "{t:$.t} = {t:@0}"),
            ("mixed", true, "{s:LOWER('A'), n:IS_NULL($.t), t:$.t}", "{s:LOWER('A'), n:IS_NULL($.t), t:$.t} = {s:'a', n:false, t:@0}"),
            ("filtered", false, "$.list[@.n = 1].t", "$.list[@.n = 1].t ANY = @0")
        };

        private static void Fill(ConnectionString settings)
        {
            using var db = new LiteDatabase(settings);
            var rows = db.GetCollection("rows");
            foreach (var index in _indexes) rows.EnsureIndex(index.Name, index.Expression, index.Unique);
            rows.Insert(_instants.Select(Row));
            db.GetCollection("ids").Insert(_instants.Select((x, i) => new BsonDocument { ["_id"] = x, ["n"] = i }));
        }

        /// <summary>The next open sorts the indexes again, as for a file of 5.0.21.</summary>
        private static void MakeFileOfVersion5(string filename, string password) =>
            IndexMigrationFixtures.Rewrite(filename, password, header =>
            {
                header[HeaderPage.P_FILE_VERSION] = 8;
                header[EnginePragmas.P_INDEX_ORDER_VERSION] = 0;
                Array.Clear(header, EnginePragmas.P_COLLATION_STAMP, 4);
            });

        private static void AssertIntact(LiteDatabase db)
        {
            var utcDate = db.UtcDate;
            db.UtcDate = true;

            db.GetCollectionNames().Should().NotContain("_rebuild_errors");
            var rows = db.GetCollection("rows");
            var ids = db.GetCollection("ids");

            rows.FindAll().Select(BsonSerializer.Serialize).Should().BeEquivalentTo(_instants.Select(Row).Select(BsonSerializer.Serialize), x => x.WithStrictOrdering());
            ids.FindAll().Select(x => x["_id"].AsDateTime).Should().Equal(_instants);

            for (var i = 0; i < _instants.Length; i++)
            {
                var instant = new BsonValue(_instants[i]);
                foreach (var index in _indexes) FindByIndex(rows, index.Name, index.Condition, instant).Should().Equal(new[] { i }, "index {0}", index.Name);
                ids.FindById(instant)["n"].AsInt32.Should().Be(i);
            }

            var first = new BsonValue(_instants[0]);
            FindByIndex(rows, "t", "$.t >= @0", first).Should().Equal(Enumerable.Range(0, _instants.Length));
            FindByIndex(rows, "uniq", "$.nested.t >= @0", first).Should().Equal(Enumerable.Range(0, _instants.Length));
            FindByIndex(rows, "document", "$.document >= {t:@0}", first).Should().Equal(Enumerable.Range(0, _instants.Length));

            db.UtcDate = utcDate;
        }

        private static int[] FindByIndex(ILiteCollection<BsonDocument> rows, string index, string predicate, BsonValue value)
        {
            var query = rows.Query().Where(BsonExpression.Create(predicate, value));
            query.GetPlan()["index"]["name"].AsString.Should().Be(index);
            return query.ToEnumerable().Select(x => x["_id"].AsInt32).ToArray();
        }

        /// <summary>A file written by LiteDB 4 with one date replaced, and encrypted the way v4 does it.</summary>
        private static byte[] V4File(DateTime instant, string password)
        {
            const int pageSize = 4096;
            var bytes = File.ReadAllBytes("../../../Resources/v4.db");
            var element = Encoding.ASCII.GetBytes("\tuploadDate\0");
            var position = Enumerable.Range(0, bytes.Length - element.Length).Single(i => element.Select((b, n) => bytes[i + n] == b).All(x => x));
            var milliseconds = (long)Math.Round((instant - new DateTime(1970, 1, 1)).TotalMilliseconds);
            BitConverter.GetBytes(milliseconds).CopyTo(bytes, position + element.Length);
            if (password == null) return bytes;

            // header: password hash and salt behind the page header, "** This is a LiteDB file **", version, change id, two page ids and user version
            const int hash = 25 + 27 + 1 + 2 + 4 + 4 + 2;
            var salt = Enumerable.Range(1, 16).Select(x => (byte)x).ToArray();
            AesEncryption.HashSHA1(password).CopyTo(bytes, hash);
            salt.CopyTo(bytes, hash + 20);
            using var aes = new AesEncryption(password, salt);
            for (var page = pageSize; page < bytes.Length; page += pageSize)
            {
                var plain = new byte[pageSize];
                Buffer.BlockCopy(bytes, page, plain, 0, pageSize);
                Buffer.BlockCopy(aes.Encrypt(plain), 0, bytes, page, pageSize);
            }
            return bytes;
        }
    }
}
