using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Internals;
using LiteDB.Tests.Regressions;
using Xunit;
using static LiteDB.Tests.Engine.OrderedIndexFixtures;

namespace LiteDB.Tests.Engine
{
    /// <summary>An impossible or interrupted rebuild of computed indexes leaves the file usable (#3191).</summary>
    public class ComputedIndexMigrationFaults_Tests
    {
        [Theory]
        [InlineData(null, ConnectionType.Direct)]
        [InlineData(null, ConnectionType.Shared)]
        [InlineData(Password, ConnectionType.Direct)]
        [InlineData(Password, ConnectionType.Shared)]
        public void Keys_that_now_collide_leave_the_file_usable_until_the_index_is_dropped(string password, ConnectionType connection)
        {
            using var file = Create(password, engine => AddStaleRows(engine, "rows", unique: true));
            var before = Bytes(file.Filename);
            var settings = new ConnectionString { Filename = file.Filename, Password = password, Connection = connection };
            for (var open = 0; open < 2; open++)
            {
                using (var db = new LiteDatabase(settings))
                {
                    Pending(db).Should().BeTrue();
                    Ids(db.GetCollection("rows"), 1).Should().Equal(1, 3);
                    Ids(db.GetCollection("rows"), 2).Should().BeEmpty();
                }
                Bytes(file.Filename).Should().Equal(before, "a rebuild that cannot succeed must not write");
            }
            using (var db = new LiteDatabase(settings))
            {
                var rows = db.GetCollection("rows");
                rows.Insert(Row(7, new BsonArray { 1 }, new BsonArray { 2 }, new BsonArray { 3 }));
                rows.DeleteMany(Distinct + " = 3").Should().Be(1);
                rows.Update(Row(3, new BsonArray { 6 })).Should().BeTrue();
                rows.DropIndex("distinct").Should().BeTrue();
            }
            using (var db = new LiteDatabase(settings))
            {
                Pending(db).Should().BeFalse();
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("distinct", Distinct);
                Ids(rows, 1).Should().Equal(1, 3);
                rows.FindById(3)["L"][0]["T"][0].AsInt32.Should().Be(6);
            }
            Revision(file.Filename, password).Should().Be(EnginePragmas.INDEX_ORDER_VERSION);
        }

        [Fact]
        public void A_collision_is_found_before_an_earlier_collection_is_written()
        {
            using var file = Create(null, engine =>
            {
                engine.Insert("large", Enumerable.Range(1, 2000).Select(i => new BsonDocument { ["_id"] = i, ["Name"] = "n" + i }), BsonAutoId.Int32);
                engine.EnsureIndex("large", "upper", "UPPER($.Name)", false);
                AddStaleRows(engine, "rows", unique: true);
            });
            var before = Bytes(file.Filename);
            new LiteEngine(new EngineSettings { Filename = file.Filename, TransactionPageLimit = 4 }).Dispose();
            Bytes(file.Filename).SequenceEqual(before).Should().BeTrue();
        }

        [Fact]
        public void A_full_database_opens_unchanged_and_migrates_with_a_larger_limit()
        {
            const int count = 2000;
            using var file = Create(count: count);
            var stored = 4L * Constants.PAGE_SIZE;
            IndexMigrationFixtures.Rewrite(file.Filename, null, header => Array.Copy(
                BitConverter.GetBytes(stored), 0, header, EnginePragmas.P_LIMIT_SIZE, 8));
            var before = Bytes(file.Filename);
            foreach (var tooSmall in new long?[] { null, stored, stored * 2 })
            {
                using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, IndexMigrationLimitSize = tooSmall }))
                {
                    Verify(db, count);
                    Pending(db).Should().BeTrue();
                    db.LimitSize.Should().Be(stored);
                }
                Bytes(file.Filename).SequenceEqual(before).Should().BeTrue();
            }

            var limit = 64L * 1024 * 1024;
            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, IndexMigrationLimitSize = limit }))
            {
                Verify(db, count);
                Pending(db).Should().BeFalse();
                db.LimitSize.Should().Be(limit);
            }
        }

        [Fact]
        public void A_limit_left_over_from_an_earlier_migration_does_not_matter()
        {
            using var file = Create();
            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, IndexMigrationLimitSize = 64L << 20 });
            Verify(db);
            Pending(db).Should().BeFalse();
            db.LimitSize.Should().Be(long.MaxValue);
        }

        [Theory]
        [InlineData("Data", true)]
        [InlineData("Index", true)]
        [InlineData("Collection", true)]
        [InlineData("Collection", false)]
        public void A_damaged_page_takes_away_only_what_it_holds(string pageType, bool computed)
        {
            using var file = Create(null, engine =>
            {
                engine.Insert("kept", Enumerable.Range(1, 50).Select(i => new BsonDocument { ["_id"] = i }), BsonAutoId.Int32);
                engine.EnsureIndex("kept", "half", "$._id / 2", false);
                engine.Insert("rows", Enumerable.Range(1, 400).Select(i => new BsonDocument { ["_id"] = i, ["Name"] = "n" + i, ["pad"] = new string('x', 200) }), BsonAutoId.Int32);
                engine.EnsureIndex("rows", "Name", computed ? "UPPER($.Name)" : "$.Name", false);
            });
            DamageLastPage(file.Filename, (PageType)Enum.Parse(typeof(PageType), pageType));
            var before = Bytes(file.Filename);
            foreach (var readOnly in new[] { true, false })
                using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, ReadOnly = readOnly }))
                {
                    Pending(db).Should().BeTrue();
                    db.GetCollection("kept").Count("$._id / 2 = 5").Should().Be(1);
                }
            Bytes(file.Filename).SequenceEqual(before).Should().BeTrue();

            using (var db = new LiteDatabase(file.Filename))
            {
                db.GetCollection("kept").Insert(new BsonDocument { ["_id"] = 51 });
                db.Rebuild();
                Pending(db).Should().BeFalse();
                db.GetCollection("kept").Count().Should().Be(51);
                db.GetCollection("rows").Count().Should().BeGreaterThan(300, "rebuild salvages what is readable");
            }
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData(null, true)]
        [InlineData(Password, false)]
        [InlineData(Password, true)]
        public void Power_loss_at_every_write_and_during_the_recovery_keeps_every_document(string password, bool wal)
        {
            using var file = Create(password, wal: wal, count: 40);
            var logName = FileHelper.GetLogFile(file.Filename);
            using var device = new IndexMigrationCrashDevice(File.ReadAllBytes(file.Filename),
                wal ? File.ReadAllBytes(logName) : Array.Empty<byte>());
            Migrate(device, password);
            device.Events.Should().Contain(new[] { "migration:log.torn-write", "checkpoint:data.torn-write" });

            var verified = new HashSet<string>();
            foreach (var image in device.Images)
            {
                using var recovery = new IndexMigrationCrashDevice(image.Data, image.Log) { FirstEventOnly = true };
                Migrate(recovery, password);
                foreach (var repeated in recovery.Images)
                {
                    if (!verified.Add(Convert.ToBase64String(repeated.Data) + ":" + Convert.ToBase64String(repeated.Log))) continue;
                    using var data = ChecksumTestFiles.Copy(repeated.Data);
                    using var log = ChecksumTestFiles.Copy(repeated.Log);
                    using var db = new LiteDatabase(new LiteEngine(Settings(data, log, password)));
                    db.Invoking(x => Verify(x, 40)).Should().NotThrow("{0}, then {1}", image.Event, repeated.Event);
                }
            }
            verified.Should().NotBeEmpty();
        }

        [Fact]
        public void A_healthy_vector_index_survives_beside_a_damaged_one()
        {
            using var file = new TempFile();
            VectorMetadataDamageFiles.CreateWithSibling(file.Filename, null, "current");
            using (var db = new LiteDatabase(file.Filename)) db.GetCollection("docs").EnsureIndex("text", "STRING($._id)");
            VectorMetadataDamageFiles.DamageEntry(file.Filename, null, "embedding", "metric");
            SetRevision(file.Filename, null, EnginePragmas.INDEX_ORDERED_VERSION);
            var before = Bytes(file.Filename);
            using (var db = new LiteDatabase(file.Filename))
            {
                Pending(db).Should().BeTrue();
                db.GetCollection("docs").Count("STRING($._id) = '1'").Should().Be(1);
            }
            Bytes(file.Filename).Should().Equal(before);
            using (var db = new LiteDatabase(file.Filename)) db.Rebuild();
            using (var db = new LiteDatabase(file.Filename))
                db.GetCollection("$indexes").FindAll().Where(x => x["collection"] == "docs").Select(x => x["name"].AsString)
                    .Should().Contain(new[] { "sibling", "text" });
        }

        private static void DamageLastPage(string filename, PageType type)
        {
            var bytes = File.ReadAllBytes(filename);
            var page = Enumerable.Range(1, bytes.Length / Constants.PAGE_SIZE - 1)
                .Last(x => bytes[x * Constants.PAGE_SIZE + BasePage.P_PAGE_TYPE] == (byte)type);
            bytes[page * Constants.PAGE_SIZE + 5000] ^= 1;
            File.WriteAllBytes(filename, bytes);
        }

        private static void Migrate(IndexMigrationCrashDevice device, string password)
        {
            using var db = new LiteDatabase(new LiteEngine(Settings(device.Data, device.Log, password)));
            Verify(db, 40);
            device.Stage = "checkpoint";
            db.Checkpoint();
            device.Armed = false;
        }

        private static EngineSettings Settings(Stream data, Stream log, string password) => new EngineSettings
            { DataStream = data, LogStream = log, Password = password, TransactionPageLimit = 4, DurableCommits = true };
    }
}
