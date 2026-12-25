using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
            db.Rebuild(new RebuildOptions { CompactStorage = CompactStorageMode.Legacy });
            AssertIntact(db);
        }

        /// <summary>The ordinary open of a 5.x file sorts its indexes again, and reads the documents to check or renew their keys.</summary>
        [Theory]
        [MemberData(nameof(ZoneAndMode))]
        public void Opening_an_older_file_keeps_every_index_key(string zone, string password, ConnectionType connection)
        {
            using var local = new LocalZone(zone);
            using var file = new TempFile();
            var settings = new ConnectionString { Filename = file.Filename, Password = password, Connection = connection };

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
            var pad = new string('x', 900); // enough key bytes for several containers, which are merged
            rows.Insert(Enumerable.Reverse(_instants).Select(x => new BsonDocument { ["t"] = x, ["pad"] = pad }));

            rows.Query().OrderBy("$.t").ToEnumerable().Select(x => x["t"].AsDateTime).Should().Equal(_instants);
            rows.Query().OrderBy("{t:$.t, pad:$.pad}").ToEnumerable().Select(x => x["t"].AsDateTime).Should().Equal(_instants);
        }

        /// <summary>Computed keys depend on local time, before and after. Reading UTC dates for them would change their meaning.</summary>
        [Theory]
        [MemberData(nameof(ZoneNames))]
        public void Computed_index_keeps_local_time(string zone)
        {
            using var local = new LocalZone(zone);
            using var file = new TempFile();
            int[][] expected;
            using (var db = new LiteDatabase(file.Filename))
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

        /// <summary>These two are stored without a conversion, so they mean the same in every zone.</summary>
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
            ["list"] = new BsonArray { new BsonDocument { ["t"] = instant } }
        };

        private static void Fill(ConnectionString settings)
        {
            using var db = new LiteDatabase(settings);
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("t", "$.t");
            rows.EnsureIndex("uniq", "$.nested.t", true);
            rows.EnsureIndex("nested", "$.nested");
            rows.EnsureIndex("multi", "$.list[*].t");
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
                FindByIndex(rows, "t", "$.t = @0", instant).Should().Equal(i);
                FindByIndex(rows, "uniq", "$.nested.t = @0", instant).Should().Equal(i);
                FindByIndex(rows, "nested", "$.nested = @0", Row(_instants[i], i)["nested"]).Should().Equal(i);
                FindByIndex(rows, "multi", "$.list[*].t ANY = @0", instant).Should().Equal(i);
                ids.FindById(instant)["n"].AsInt32.Should().Be(i);
            }

            foreach (var name in new[] { "t", "uniq", "multi" })
            {
                var path = name == "t" ? "$.t" : name == "uniq" ? "$.nested.t" : "$.list[*].t ANY";
                FindByIndex(rows, name, path + " >= @0", BsonValue.MinValue).Should().Equal(Enumerable.Range(0, _instants.Length), "index {0} is in order", name);
            }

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
