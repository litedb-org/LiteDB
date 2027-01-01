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
    public partial class RepeatedLocalHour_Tests
    {
        private const string Password = "zone-password";

        public static readonly string[] Zones = { "UTC", "Europe/Vienna", "Europe/Moscow", "America/New_York", "Australia/Lord_Howe" };

        /// <summary>Every 30 minutes around the changes of the zones above, and close to both ends of the range. In order, no value twice.</summary>
        private static readonly DateTime[] _instants = new[]
            {
                new DateTime(1, 1, 1, 0, 20, 0),     // no full hours: 05:00 is DateTime.MinValue as a local time of New York on Windows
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

            // the password does not change how a date is read: a few are enough
            var instants = password == null ? _instants : _instants.Where(x => x.Month == 10 && x.Year == 2020);
            foreach (var instant in instants.Concat(new[] { DateTime.MinValue, DateTime.MaxValue }))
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
                File.ReadAllBytes(backup).SequenceEqual(source).Should().BeTrue("the source is kept byte for byte");
                File.Delete(backup);
            }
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

            Bytes(rows.FindAll()).Should().Equal(Bytes(_instants.Select(Row)));
            ids.FindAll().Select(x => x["_id"].AsDateTime).Should().Equal(_instants);

            // Shared mode opens the engine for every call. A transaction keeps it open, else this takes minutes on .NET Framework.
            db.BeginTrans().Should().BeTrue();
            for (var i = 0; i < _instants.Length; i++)
            {
                var instant = new BsonValue(_instants[i]);
                foreach (var index in _indexes) FindByIndex(rows, index.Name, index.Condition, instant).Should().Equal(new[] { i }, "index {0}", index.Name);
                ids.FindById(instant)["n"].AsInt32.Should().Be(i);
            }
            db.Commit().Should().BeTrue();

            var first = new BsonValue(_instants[0]);
            FindByIndex(rows, "t", "$.t >= @0", first).Should().Equal(Enumerable.Range(0, _instants.Length));
            FindByIndex(rows, "uniq", "$.nested.t >= @0", first).Should().Equal(Enumerable.Range(0, _instants.Length));
            FindByIndex(rows, "document", "$.document >= {t:@0}", first).Should().Equal(Enumerable.Range(0, _instants.Length));

            db.UtcDate = utcDate;
        }

        /// <summary>The stored bytes as text, because comparing arrays of bytes takes minutes on .NET Framework.</summary>
        private static IEnumerable<string> Bytes(IEnumerable<BsonDocument> documents) =>
            documents.Select(x => Convert.ToBase64String(BsonSerializer.Serialize(x))).ToList();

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
