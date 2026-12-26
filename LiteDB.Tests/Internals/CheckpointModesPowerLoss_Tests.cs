using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Internals
{
    /// <summary>
    /// Modeled power loss (lost, reordered and torn unsynced writes; synced bytes honored) at every
    /// write and sync of a checkpoint, for each mode (docs/checkpoint-modes.md). Mode 4 is the control:
    /// the same images and oracle must hold for mode 2.
    /// </summary>
    public class CheckpointModesPowerLoss_Tests
    {
        [Theory]
        [InlineData(4, null)]
        [InlineData(4, "secret")]
        [InlineData(2, null)]
        [InlineData(2, "secret")]
        public void EveryPowerLossImageOfACheckpoint_RecoversEveryCommit(int mode, string password)
        {
            using var scenario = new CheckpointModeScenario(mode, password);
            scenario.Record();
            scenario.Db.Checkpoint();
            scenario.Stop();
            var images = scenario.CrashImages().ToList();
            images.Count.Should().BeGreaterThan(30, "every write and sync of the checkpoint is a crash point");
            foreach (var (label, data, log) in images)
                CheckpointModeScenario.AssertRecovered(data, log, password, mode, label);
        }

        [Theory]
        [InlineData(2, 4, null)]
        [InlineData(2, 4, "secret")]
        [InlineData(4, 2, null)]
        [InlineData(1, 4, null)]
        [InlineData(1, 2, "secret")]
        public void SwitchingModesAcrossACrash_Recovers(int written, int reopened, string password)
        {
            using var scenario = new CheckpointModeScenario(written, password);
            scenario.Record();
            scenario.Db.Checkpoint();
            scenario.Stop();
            // Mode 1 promises only process-crash recovery: the operating system keeps every write.
            foreach (var (label, data, log) in scenario.CrashImages(processCrashOnly: written == 1))
                CheckpointModeScenario.AssertRecovered(data, log, password, reopened, label);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void Mode1_ProcessCrashAtEveryBoundary_Recovers(string password)
        {
            using var scenario = new CheckpointModeScenario(1, password);
            scenario.Record();
            scenario.Db.Checkpoint();
            scenario.Stop();
            foreach (var (label, data, log) in scenario.CrashImages(processCrashOnly: true))
                CheckpointModeScenario.AssertRecovered(data, log, password, 1, label);
        }

        [Fact]
        public void Mode1_PowerLoss_IsNotRecoverable_TheHarnessDetectsIt()
        {
            // Positive control for the oracle and images above: mode 1 skips the WAL sync, so some
            // power-loss image must lose the torn header's only recovery copy.
            using var scenario = new CheckpointModeScenario(1, null);
            scenario.Record();
            scenario.Db.Checkpoint();
            scenario.Stop();
            var failures = 0;
            foreach (var (label, data, log) in scenario.CrashImages())
            {
                try { CheckpointModeScenario.AssertRecovered(data, log, null, 4, label); }
                catch (Exception) { failures++; }
            }
            failures.Should().BeGreaterThan(0, "mode 1 is documented as unsafe on power loss");
        }

        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void NewGenerationOverwritingThePreviousChain_NeverReplaysItsPrefix(string password)
        {
            // Unsynced commits of the next generation partly overwrite the previous chain, whose
            // truncation was not durable either. Its first frame is a complete header-only commit
            // (user version 1): replaying it alone would roll the header back.
            using var scenario = new CheckpointModeScenario(2, password, durableCommits: false);
            scenario.Record();
            scenario.Db.Checkpoint();
            scenario.Db.GetCollection("c1").Update(CheckpointModeScenario.Docs(3));
            scenario.Db.GetCollection("c2").Update(CheckpointModeScenario.Docs(3));
            scenario.Stop();
            var count = scenario.Events.Count;
            // The checkpoint's data sync is the last data event: that image is durable.
            var dataImage = CheckpointModeDevice.Image(scenario.Events, count, scenario.Data, scenario.DataStart, "none");
            var reached = false;
            foreach (var variant in new[] { "none", "all", "last", "first-lost", "torn-last", "stale:all", "stale:first-lost", "stale:last", "stale:only:1", "stale:only:2" })
            {
                var log = CheckpointModeDevice.Image(scenario.Events, count, scenario.Log, scenario.LogStart, variant);
                if (password == null && variant == "stale:first-lost") reached |= FirstFrameIsCompleteCommit(log);
                AssertNoRollback(dataImage, log, password, variant);
            }
            if (password == null) reached.Should().BeTrue("the test must reach a stale, complete first transaction");
        }

        private static bool FirstFrameIsCompleteCommit(byte[] log)
        {
            if (log.Length < WalChecksum.FrameSize) return false;
            var frame = log.Take(WalChecksum.FrameSize).ToArray();
            var trailer = new BufferSlice(frame, PAGE_SIZE, WalChecksum.MetadataSize);
            return WalChecksum.IsFrame(frame, 0) && frame[BasePage.P_PAGE_TYPE] == (byte)PageType.Header &&
                trailer.ReadInt64(44) == 1 && trailer.ReadUInt32(32) == 1;
        }

        private static void AssertNoRollback(byte[] dataBytes, byte[] logBytes, string password, string label)
        {
            using var data = ChecksumTestFiles.Copy(dataBytes);
            using var log = ChecksumTestFiles.Copy(logBytes);
            foreach (var readOnly in new[] { true, false, true })
            {
                using var engine = new LiteEngine(CheckpointModeScenario.Settings(data, log, password, 2, readOnly: readOnly));
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.UserVersion.Should().Be(2, label + ": the header never rolls back");
                db.GetCollection("c0").Find(Query.EQ("value", 2)).Count().Should().Be(6, label);
                foreach (var name in new[] { "c1", "c2" })
                {
                    // Each unsynced update commits entirely or not at all; never an older version.
                    var values = db.GetCollection(name).Find(Query.GTE("_id", 1)).Select(d => d["value"].AsInt32).Distinct().ToArray();
                    values.Should().ContainSingle(label + " " + name).Which.Should().BeOneOf(1, 3);
                }
            }
        }

        [Theory]
        [InlineData(4, null, "torn64-last")]
        [InlineData(2, null, "torn64-last")]
        [InlineData(2, "secret", "torn64-last")]
        [InlineData(4, null, "all")]
        [InlineData(2, null, "all")]
        [InlineData(2, "secret", "all")]
        public void DamagedRedoAfterTheCopyStarted_FailsClosed(int mode, string password, string header)
        {
            // Media damage to synced redo is not a power-loss state, but once the copy has written the
            // header (torn, or complete while other pages are not) nothing may be certified from the rest.
            using var scenario = new CheckpointModeScenario(mode, password);
            scenario.Record();
            scenario.Db.Checkpoint();
            scenario.Stop();
            var preamble = password == null ? 0 : PAGE_SIZE;
            var headerWrite = scenario.Events.FindIndex(e => e.Device == scenario.Data && e.Bytes != null && e.Position == preamble);
            headerWrite.Should().BeGreaterThan(0);
            var data = CheckpointModeDevice.Image(scenario.Events, headerWrite + 1, scenario.Data, scenario.DataStart, header);
            var log = CheckpointModeDevice.Image(scenario.Events, headerWrite + 1, scenario.Log, scenario.LogStart, "none");
            data.Should().NotEqual(scenario.DataStart, "the copy has changed the header");
            log[preamble + 100] ^= 0x5A;
            using var dataStream = ChecksumTestFiles.Copy(data);
            using var logStream = ChecksumTestFiles.Copy(log);
            foreach (var readOnly in new[] { true, false })
            {
                Action open = () =>
                {
                    using var engine = new LiteEngine(CheckpointModeScenario.Settings(dataStream, logStream, password, mode, readOnly: readOnly));
                };
                open.Should().Throw<Exception>();
                dataStream.ToArray().Should().Equal(data, "a refused open changes neither file");
                logStream.ToArray().Should().Equal(log);
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void DamagedRedoAfterACopyStartedFromAFlaggedHeader_FailsClosed(string password)
        {
            // An interrupted copy can leave a durable page 0 with the copy flag that recovery does not
            // rewrite. The next checkpoint must not take that page as an untouched footer copy.
            using var first = new CheckpointModeScenario(2, password);
            first.Record();
            first.Db.Checkpoint();
            first.Stop();
            var preamble = password == null ? 0 : PAGE_SIZE;
            var flagWrite = first.Events.FindIndex(e => e.Device == first.Data && e.Bytes != null && e.Position == preamble);
            var crashedData = CheckpointModeDevice.Image(first.Events, flagWrite + 1, first.Data, first.DataStart, "all");
            var crashedLog = CheckpointModeDevice.Image(first.Events, flagWrite + 1, first.Log, first.LogStart, "all");

            var events = new System.Collections.Generic.List<CheckpointModeDevice.Event>();
            using var data = Device(events, crashedData);
            using var log = Device(events, crashedLog);
            using var engine = new LiteEngine(CheckpointModeScenario.Settings(data, log, password, 2));
            using var db = new LiteDatabase(engine, disposeOnClose: false) { CheckpointSize = 0 };
            Plain(data.Durable, password)[WalGeneration.CopyFlagPosition].Should().Be(WalGeneration.CopyFlag,
                "writable recovery keeps the flagged page 0: the precondition of this test");
            db.GetCollection("c3").Upsert(CheckpointModeScenario.Docs(1));
            var dataStart = data.Durable;
            var logStart = log.Durable;
            var logSyncs = log.Syncs;
            data.Recording = log.Recording = true;
            db.Checkpoint();
            data.Recording = log.Recording = false;
            var checkpointLogSyncs = log.Syncs - logSyncs;

            var dataSync = events.FindIndex(e => e.Device == data && e.Synced != null);
            var checkedImages = 0;
            for (var count = 1; count <= dataSync; count++)
            {
                if (events[count - 1].Device != data || events[count - 1].Bytes == null) continue;
                foreach (var variant in new[] { "all", "first-lost" })
                {
                    var image = CheckpointModeDevice.Image(events, count, data, dataStart, variant);
                    if (image.SequenceEqual(dataStart)) continue;
                    var damaged = CheckpointModeDevice.Image(events, count, log, logStart, "none");
                    damaged[preamble + 100] ^= 0x5A;
                    using var dataStream = ChecksumTestFiles.Copy(image);
                    using var logStream = ChecksumTestFiles.Copy(damaged);
                    Action open = () =>
                    {
                        using var recovered = new LiteEngine(CheckpointModeScenario.Settings(dataStream, logStream, password, 2));
                    };
                    open.Should().Throw<Exception>($"event {count} data={variant}: redo damaged after the copy started");
                    dataStream.ToArray().Should().Equal(image);
                    logStream.ToArray().Should().Equal(damaged);
                    checkedImages++;
                }
            }
            checkedImages.Should().BeGreaterThan(4);
            checkpointLogSyncs.Should().Be(2, "a flagged durable header is checkpointed with four syncs");
        }

        private static CheckpointModeDevice Device(System.Collections.Generic.List<CheckpointModeDevice.Event> events, byte[] bytes)
        {
            var device = new CheckpointModeDevice(events);
            device.Write(bytes, 0, bytes.Length);
            device.Position = 0;
            device.FlushToDisk();
            device.Syncs = 0;
            return device;
        }

        private static byte[] Plain(byte[] data, string password)
        {
            using var factory = new StreamFactory(ChecksumTestFiles.Copy(data), password);
            using var stream = factory.GetStream(false, false);
            var page = new byte[PAGE_SIZE];
            stream.Position = 0;
            stream.ReadRequired(page, 0, page.Length);
            return page;
        }

        [Fact]
        public void DamagedRedoBehindTheFinalHeader_IsReportedAsAnInvalidTail()
        {
            // Documented for mode 2: next to the copy's final header the damage is indistinguishable from a newer
            // generation. If the data has all pages, the verified prefix is kept and the invalid tail reported.
            using var scenario = new CheckpointModeScenario(2, null);
            scenario.Record();
            scenario.Db.Checkpoint();
            scenario.Stop();
            var sync = scenario.Events.FindIndex(e => e.Device == scenario.Data && e.Synced != null);
            var data = CheckpointModeDevice.Image(scenario.Events, sync, scenario.Data, scenario.DataStart, "all");
            var log = CheckpointModeDevice.Image(scenario.Events, sync, scenario.Log, scenario.LogStart, "none");
            log[100] ^= 0x5A;
            // The other pages of the copy were lost: only the log has them, so it is not cut (#2785).
            var incomplete = CheckpointModeDevice.Image(scenario.Events, sync, scenario.Data, scenario.DataStart, "last");
            Action open = () => new LiteEngine(CheckpointModeScenario.Settings(ChecksumTestFiles.Copy(incomplete), ChecksumTestFiles.Copy(log), null, 2, readOnly: true)).Dispose();
            open.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_DATABASE);
            using var engine = new LiteEngine(CheckpointModeScenario.Settings(ChecksumTestFiles.Copy(data), ChecksumTestFiles.Copy(log), null, 2, readOnly: true));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var info = db.GetCollection("$database").FindAll().Single();
            info["recoveryInvalidWalTail"].AsBoolean.Should().BeTrue();
            info["recoveryDiscardedWalBytes"].AsInt64.Should().BeGreaterThan(0);
        }
    }
}
