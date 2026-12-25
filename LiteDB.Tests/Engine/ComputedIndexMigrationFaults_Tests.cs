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
    /// <summary>Interruption, damage and failing storage during the rebuild of computed indexes leave the file usable (#3191).</summary>
    public class ComputedIndexMigrationFaults_Tests
    {
        [Theory]
        [InlineData("Index")]
        [InlineData("VectorIndex")]
        public void Any_damaged_index_page_leaves_the_documents_usable(string pageType)
        {
            using var source = Create(null, engine =>
            {
                engine.Insert("rows", Enumerable.Range(1, 400).Select(i => new BsonDocument { ["_id"] = i, ["Name"] = "n" + i }), BsonAutoId.Int32);
                engine.EnsureIndex("rows", "Name", "$.Name", false);
                engine.EnsureIndex("rows", "upper", "UPPER($.Name)", false);
                engine.EnsureVectorIndex("rows", "vector", "[$._id, 1]", new VectorIndexOptions(2, VectorDistanceMetric.Euclidean));
            });
            var original = File.ReadAllBytes(source.Filename);
            var pages = PagesOf(original, (PageType)Enum.Parse(typeof(PageType), pageType));
            pages.Length.Should().BeGreaterThan(2);
            foreach (var page in pages)
            {
                // A page of the primary key hides documents at any revision, so compare with the current one.
                var reachable = new int[2];
                foreach (var revision in new[] { EnginePragmas.INDEX_ORDER_VERSION, EnginePragmas.INDEX_ORDERED_VERSION })
                {
                    using var file = new TempFile();
                    var bytes = (byte[])original.Clone();
                    bytes[page * Constants.PAGE_SIZE + 5000] ^= 1;
                    File.WriteAllBytes(file.Filename, bytes);
                    SetRevision(file.Filename, null, revision);
                    foreach (var shared in new[] { ConnectionType.Direct, ConnectionType.Shared })
                    {
                        var settings = new ConnectionString { Filename = file.Filename, Connection = shared };
                        using (var other = new LiteDatabase(settings)) other.GetCollection("other").Insert(new BsonDocument());
                        using var db = new LiteDatabase(settings);
                        try { reachable[revision - 1] += db.GetCollection("rows").FindAll().Count(); }
                        catch (LiteException ex) when (ex.ErrorCode == LiteException.CHECKSUM_MISMATCH) { }
                    }
                }
                reachable[0].Should().Be(reachable[1], "page {0} must hide no more than at the current revision", page);
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData(Password)]
        public void A_full_disk_postpones_the_rebuild(string password)
        {
            using var file = Create(password, count: 40);
            using var data = ChecksumTestFiles.Copy(File.ReadAllBytes(file.Filename));
            using var log = new FailingLog { DiskFull = true };
            using (var db = new LiteDatabase(new LiteEngine(Settings(data, log, password))))
            {
                Verify(db, 40);
                Pending(db).Should().BeTrue();
            }
            log.Failures.Should().BeGreaterThan(0);
            log.DiskFull = false;
            using (var db = new LiteDatabase(new LiteEngine(Settings(data, log, password))))
            {
                Verify(db, 40);
                Pending(db).Should().BeFalse();
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_failing_device_or_sync_is_not_hidden(bool sync)
        {
            using var file = Create(count: 40);
            using var data = ChecksumTestFiles.Copy(File.ReadAllBytes(file.Filename));
            using var log = new FailingLog { DeviceError = !sync, SyncError = sync };
            Action open = () => new LiteEngine(Settings(data, log, null)).Dispose();
            open.Should().Throw<IOException>();
            log.DeviceError = log.SyncError = false;
            using var db = new LiteDatabase(new LiteEngine(Settings(data, log, null)));
            Verify(db, 40);
            Pending(db).Should().BeFalse();
        }

        [Fact]
        public void Damaged_vector_metadata_elsewhere_does_not_stop_the_rebuild()
        {
            using var file = new TempFile();
            VectorMetadataDamageFiles.CreateWithSibling(file.Filename, null, "current");
            using (var engine = new LiteEngine(file.Filename)) AddStaleRows(engine, "rows");
            VectorMetadataDamageFiles.DamageEntry(file.Filename, null, "embedding", "metric");
            SetRevision(file.Filename, null, EnginePragmas.INDEX_ORDERED_VERSION);
            using var db = new LiteDatabase(file.Filename);
            Pending(db).Should().BeFalse();
            Ids(db.GetCollection("rows"), 1).Should().Equal(1, 3);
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
                    Pending(db).Should().BeFalse("{0}, then {1}", image.Event, repeated.Event);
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
            var page = PagesOf(bytes, type).Last();
            bytes[page * Constants.PAGE_SIZE + 5000] ^= 1;
            File.WriteAllBytes(filename, bytes);
        }

        private static int[] PagesOf(byte[] bytes, PageType type) => Enumerable.Range(1, bytes.Length / Constants.PAGE_SIZE - 1)
            .Where(x => bytes[x * Constants.PAGE_SIZE + BasePage.P_PAGE_TYPE] == (byte)type).ToArray();

        private sealed class FailingLog : MemoryStream, IDurableStream
        {
            internal bool DiskFull, DeviceError, SyncError;
            internal int Failures;

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (DiskFull || DeviceError) Fail(DiskFull);
                base.Write(buffer, offset, count);
            }

            public void FlushToDisk() { if (SyncError) Fail(true); }

            // The code that .NET reports for a full disk on this system, or for an I/O device error.
            private void Fail(bool full)
            {
                Failures++;
                var windows = Path.DirectorySeparatorChar == '\\';
                var code = full ? (windows ? unchecked((int)0x80070070) : 28) : (windows ? unchecked((int)0x8007045D) : 5);
                throw new IOException("Injected log failure", code);
            }
        }

        private static void Migrate(IndexMigrationCrashDevice device, string password)
        {
            using var db = new LiteDatabase(new LiteEngine(Settings(device.Data, device.Log, password)));
            Verify(db, 40);
            Pending(db).Should().BeFalse();
            device.Stage = "checkpoint";
            db.Checkpoint();
            device.Armed = false;
        }

        private static EngineSettings Settings(Stream data, Stream log, string password) => new EngineSettings
            { DataStream = data, LogStream = log, Password = password, TransactionPageLimit = 4, DurableCommits = true };
    }
}
