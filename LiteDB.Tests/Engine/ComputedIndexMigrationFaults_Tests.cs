using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Internals;
using LiteDB.Tests.Regressions;
using LiteDB.Vector;
using Xunit;
using static LiteDB.Tests.Engine.OrderedIndexFixtures;

namespace LiteDB.Tests.Engine
{
    /// <summary>A refused or interrupted rebuild of computed indexes leaves the file usable (#3191).</summary>
    public class ComputedIndexMigrationFaults_Tests
    {
        [Theory]
        [InlineData(null, ConnectionType.Direct)]
        [InlineData(null, ConnectionType.Shared)]
        [InlineData(Password, ConnectionType.Direct)]
        [InlineData(Password, ConnectionType.Shared)]
        public void Keys_that_now_collide_refuse_the_open_and_change_nothing(string password, ConnectionType connection)
        {
            using var file = Create(password, unique: true);
            var before = Bytes(file.Filename);
            Action open = () =>
            {
                using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Password = password, Connection = connection });
                db.GetCollection("rows").Count();
            };
            for (var i = 0; i < 2; i++)
                open.Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INDEX_DUPLICATE_KEY);
            Bytes(file.Filename).Should().Equal(before);

            using (var db = new LiteDatabase(new ConnectionString
                { Filename = file.Filename, Password = password, ReadOnly = true, LegacyIndexScan = true }))
                db.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 3);
            Bytes(file.Filename).Should().Equal(before);
        }

        [Fact]
        public void A_full_database_is_refused_unchanged_and_migrates_with_a_larger_limit()
        {
            const int count = 2000;
            using var file = Create(count: count);
            IndexMigrationFixtures.Rewrite(file.Filename, null, header => Array.Copy(
                BitConverter.GetBytes(4L * Constants.PAGE_SIZE), 0, header, EnginePragmas.P_LIMIT_SIZE, 8));
            var before = Bytes(file.Filename);
            Action open = () => new LiteDatabase(file.Filename).Dispose();
            open.Should().Throw<LiteException>().WithMessage("*capacity*index migration limit size*");
            Bytes(file.Filename).Should().Equal(before);
            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, ReadOnly = true, LegacyIndexScan = true }))
                Verify(db, count);

            var limit = 64L * 1024 * 1024;
            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, IndexMigrationLimitSize = limit }))
            {
                Verify(db, count);
                db.LimitSize.Should().Be(limit);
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
        public void A_damaged_vector_index_does_not_stop_the_other_indexes_from_being_rebuilt()
        {
            using var file = Create();
            using (var db = new LiteDatabase(file.Filename))
            {
                var docs = db.GetCollection("docs");
                docs.EnsureIndex("embedding", "IIF(true, $.Embedding, null)", new VectorIndexOptions(2, VectorDistanceMetric.Euclidean));
                docs.Insert(VectorMetadataDamageFiles.VectorDocument(1, 1f, 1f));
            }
            VectorMetadataDamageFiles.Damage(file.Filename, null, "incomplete");
            SetRevision(file.Filename, null, EnginePragmas.INDEX_ORDERED_VERSION);
            using (var db = new LiteDatabase(file.Filename))
            {
                Verify(db);
                db.GetCollection("docs").FindAll().Should().HaveCount(1);
            }
            Revision(file.Filename).Should().Be(EnginePragmas.INDEX_ORDER_VERSION);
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
