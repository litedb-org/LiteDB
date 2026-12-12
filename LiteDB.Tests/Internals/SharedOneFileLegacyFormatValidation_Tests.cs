#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using LiteDB.Tests.Regressions;
using Xunit;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    // The open-time rules of #3137 against states the default one-file Shared path meets or
    // produces itself: the offline upgrade from legacy coordination files, a genuine legacy
    // (5.x) data and log pair, and a crash while a retained writer tenure has left committed
    // and abandoned pages in the log.
    [Trait("Category", "IoSafety")]
    public class SharedOneFileLegacyFormatValidation_Tests
    {
        // The offline upgrade retires coordination files before the first protected engine
        // open validates the database. A refused pair must stay byte-identical through that,
        // refuse again, and open once the documented remedy is applied.
        [OneFileTheory]
        [InlineData(null, false)]
        [InlineData("migration-power-loss", false)]
        [InlineData(null, true)]
        [InlineData("migration-power-loss", true)]
        public void Refused_pair_beside_legacy_coordination_files_stays_intact_through_the_default_Shared_open(string password, bool readOnly)
        {
            using var source = new ConvertedWalFiles(password);
            var directory = Path.Combine(SharedMappedDirectory.Root, "litedb-3137-upgrade-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var filename = Path.Combine(directory, "test.db");
                var log = FileHelper.GetLogFile(filename);
                File.WriteAllBytes(source.Filename, source.Legacy);
                File.Delete(source.LogName);
                string[] expected;
                using (var db = source.Open(readOnly: true)) expected = Rows(db);
                expected.Should().NotBeEmpty();

                File.WriteAllBytes(filename, source.Legacy);
                File.WriteAllBytes(log, source.Wal);
                SeedLegacyCoordination(filename, complete: !readOnly);
                SharedOfflineUpgrade.HasLegacyRemnants(filename).Should().BeTrue();

                // No SharedOneFile choice: the selection an application gets by default.
                Func<string[]> read = () =>
                {
                    var settings = new EngineSettings { Filename = filename, Password = password, ReadOnly = readOnly, LegacyIndexScan = readOnly };
                    using var engine = new SharedEngine(settings);
                    using var db = new LiteDatabase(engine, disposeOnClose: false);
                    return Rows(db);
                };
                for (var open = 0; open < 2; open++)
                {
                    read.Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INVALID_DATABASE)
                        .WithMessage("*log*data file*");
                    File.ReadAllBytes(filename).Should().Equal(source.Legacy);
                    File.ReadAllBytes(log).Should().Equal(source.Wal, "recovery evidence must survive the coordination upgrade and the refusal");
                }
                // A read-only default open keeps legacy coordination and never retires it.
                if (readOnly) SharedOfflineUpgrade.HasLegacyRemnants(filename).Should().BeTrue();

                File.Delete(log);
                read().Should().Equal(expected);
                if (readOnly)
                {
                    File.ReadAllBytes(filename).Should().Equal(source.Legacy);
                    SharedOfflineUpgrade.HasLegacyRemnants(filename).Should().BeTrue();
                }
                else
                {
                    SharedOfflineUpgrade.HasLegacyRemnants(filename).Should()
                        .BeFalse("the accepted database is a one-file participant; the upgrade is complete");
                    read().Should().Equal(expected);
                }
            }
            finally { WindowsFileRelease.DeleteDirectory(directory); }
        }

        // The control for the refusal above: data and log written by released 5.0.21 (one
        // checkpointed row, one committed row only in the log) are a legacy pair that Shared
        // openers must accept. The read-only default open replays the log without changing a
        // byte; a writable lease-file open then drains it and converts the database.
        [OneFileTheory]
        [InlineData(null)]
        [InlineData("wal-secret")]
        public void Genuine_5_0_21_data_and_log_are_replayed_read_only_by_default_and_converted_by_lease_file_Shared(string password)
        {
            var directory = Path.Combine(SharedMappedDirectory.Root, "litedb-3137-genuine-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var filename = Path.Combine(directory, "test.db");
                var log = FileHelper.GetLogFile(filename);
                var data = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", password == null ? "plain.db" : "encrypted.db");
                var wal = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", password == null ? "plain-log.db" : "encrypted-log.db");
                File.WriteAllBytes(filename, data);
                File.WriteAllBytes(log, wal);
                Func<EngineSettings, (int[] Values, bool OneFile)> read = settings =>
                {
                    settings.Filename = filename;
                    settings.Password = password;
                    SharedMemoryReaderTable table;
                    int[] values;
                    using (var engine = new SharedEngine(settings))
                    using (var db = new LiteDatabase(engine, disposeOnClose: false))
                    {
                        table = engine.MappedReaderTable;
                        values = db.GetCollection("rows").FindAll().OrderBy(x => x["_id"].AsInt32).Select(x => x["value"].AsInt32).ToArray();
                    }
                    if (table != null) SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(5)).Should().BeTrue();
                    return (values, table != null);
                };
                for (var open = 0; open < 2; open++)
                {
                    // No SharedOneFile choice: the default selection.
                    var result = read(new EngineSettings { ReadOnly = true, LegacyIndexScan = true });
                    result.Values.Should().Equal(new[] { 7, 8 }, "the committed row that exists only in the legacy log must be replayed");
                    result.OneFile.Should().BeTrue("a database without legacy coordination files is a one-file participant, also read-only");
                    File.ReadAllBytes(filename).Should().Equal(data, "a read-only participant must not run destructive recovery");
                    File.ReadAllBytes(log).Should().Equal(wal);
                }
                for (var open = 0; open < 2; open++)
                    read(new EngineSettings { SharedOneFile = false }).Values.Should().Equal(7, 8);
                if (password == null)
                    File.ReadAllBytes(filename)[HeaderPage.P_FILE_VERSION].Should().BeGreaterThanOrEqualTo(HeaderPage.CHECKSUM_FILE_VERSION,
                        "the writable open drains the legacy log and converts the database");
                // The converted database is an ordinary one-file participant.
                var converted = read(new EngineSettings { SharedOneFile = true });
                converted.Values.Should().Equal(7, 8);
                converted.OneFile.Should().BeTrue();
                using var direct = new LiteDatabase(new ConnectionString { Filename = filename, Password = password });
                direct.GetCollection("rows").FindAll().OrderBy(x => x["_id"].AsInt32).Select(x => x["value"].AsInt32).Should().Equal(7, 8);
            }
            finally { WindowsFileRelease.DeleteDirectory(directory); }
        }

        // The tenure keeps its core open and hands off without a checkpoint, so a crash leaves
        // a log with committed pages and pages of a transaction that never completed. Every
        // opener validates that image again and must accept it.
        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public void Crash_image_of_a_retained_tenure_is_accepted_by_every_opener(string password)
        {
            using var files = new SharedOneFilePublicationFixture(password);
            var directory = Path.Combine(SharedMappedDirectory.Root, "litedb-3137-image-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var image = Path.Combine(directory, "test.db");
                var imageLog = FileHelper.GetLogFile(image);
                var settings = files.Settings;
                settings.TransactionPageLimit = 8;
                long committed;
                using (var engine = new SharedEngine(settings))
                using (var db = new LiteDatabase(engine, disposeOnClose: false))
                {
                    db.GetCollection("docs").Update(Row(1, 1)).Should().BeTrue();
                    engine.Pin.Should().NotBeNull("the writer tenure keeps its core, and so the log, after the commit");
                    committed = new FileInfo(files.Log).Length;
                    committed.Should().BeGreaterThan(0);
                    db.BeginTrans().Should().BeTrue();
                    db.GetCollection("abort").Insert(Enumerable.Range(1, 200).Select(id => Row(id, 9)));
                    SpinWait.SpinUntil(() => new FileInfo(files.Log).Length > committed, TimeSpan.FromSeconds(5)).Should()
                        .BeTrue("the open transaction must have spilled unconfirmed pages into the log");
                    Copy(files.Filename, image);
                    Copy(files.Log, imageLog);
                    db.Rollback().Should().BeTrue();
                }
                var wal = File.ReadAllBytes(imageLog);
                wal.LongLength.Should().BeGreaterThan(committed);

                foreach (var readOnly in new[] { true, false })
                {
                    // Twice each: the first writable open recovers, the second meets its result.
                    for (var open = 0; open < 2; open++)
                    {
                        using var engine = new SharedEngine(new EngineSettings { Filename = image, Password = password, ReadOnly = readOnly });
                        engine.MappedReaderTable.Should().NotBeNull("the image has no legacy coordination files");
                        using var db = new LiteDatabase(engine, disposeOnClose: false);
                        Verify(db, 1);
                        db.GetCollection("abort").Count().Should().Be(0);
                    }
                    if (readOnly) File.ReadAllBytes(imageLog).Should().Equal(wal, "a read-only participant must not run destructive recovery");
                }
                using (var direct = new LiteDatabase(new ConnectionString { Filename = image, Password = password }))
                {
                    Verify(direct, 1);
                    direct.GetCollection("abort").Count().Should().Be(0);
                }
            }
            finally { WindowsFileRelease.DeleteDirectory(directory); }
        }

        private static string[] Rows(LiteDatabase db) =>
            db.GetCollection("rows").FindAll().OrderBy(x => x["_id"]).Select(x => x.ToString()).ToArray();

        // What a legacy Shared family leaves behind; a read-only peer only ever leaves leases.
        private static void SeedLegacyCoordination(string filename, bool complete)
        {
            Directory.CreateDirectory(filename + "-readers");
            var name = Path.Combine(filename + "-readers", "slots-" + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(name + ".lease", Array.Empty<byte>());
            File.WriteAllBytes(name + ".slots", new byte[8]);
            if (!complete) return;
            var header = new SharedCoordinationProtocol.Header(SharedCoordinationProtocol.CreateParticipation(filename), false);
            File.WriteAllBytes(filename + "-shared-live", header.Bytes);
            File.WriteAllBytes(filename + "-shared-state", SharedCoordinationProtocol.CreatePage(header));
            File.WriteAllBytes(filename + "-shared-disabled", BitConverter.GetBytes(SharedCoordinationProtocol.Magic));
            File.WriteAllBytes(filename + "-shm", SharedCoordinationProtocol.CreatePage(header));
        }

        private static void Copy(string from, string to)
        {
            using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var target = File.Create(to);
            source.CopyTo(target);
        }
    }
}
#endif
