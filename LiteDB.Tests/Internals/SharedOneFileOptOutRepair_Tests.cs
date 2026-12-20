#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    /// <summary>
    /// Q1 (owner decision 2026-12-17): a mapped writer repairs a publication fence that ONLY its own
    /// opted-out commits (DurableCommits = false) set, by syncing its WAL and directory and publishing
    /// as the protected opener does. Every other reason stays fenced for protected recovery.
    /// </summary>
    [Collection("SharedOneFilePublication")]
    public class SharedOneFileOptOutRepair_Tests
    {
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Writer_repairs_a_fence_only_its_opted_out_commits_set(bool durable)
        {
            using var files = new SharedOneFilePublicationFixture();
            var settings = files.Settings;
            settings.DurableCommits = durable;
            using var engine = new SharedEngine(settings);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var table = engine.MappedReaderTable;
            var map = table.Authority.Map;
            var stages = new List<string>();
            long reuse = 0, committed = 0;
            SharedMemoryReaderTable.PublicationStage = stage =>
            {
                lock (stages) stages.Add(stage);
                if (stage == "writer-opted-out" || stage == "commit-version")
                {
                    reuse = map.Load(SharedMemoryLayout.ReuseEpoch);
                    committed = map.Load(SharedMemoryLayout.CommittedVersion);
                }
            };
            try
            {
                db.GetCollection("docs").Update(Row(1, 1)).Should().BeTrue();
                EndTenure(engine);
                lock (stages)
                {
                    stages.Contains("writer-opted-out").Should().Be(!durable, "only an opted-out commit takes the opt-out fence");
                    stages.Contains("writer-uncertain").Should().BeFalse("a healthy opted-out commit is not an uncertain fence");
                    stages.Contains("opt-out-repair-end").Should().Be(!durable, "the writer repairs its own opted-out fence");
                }
                Quiet(table);
                if (!durable)
                {
                    map.Load(SharedMemoryLayout.ReuseEpoch).Should().Be(reuse + 1, "slots reused while fenced were not counted");
                    map.Load(SharedMemoryLayout.CommittedVersion).Should().BeGreaterThan(committed, "the repaired commit is published");
                }
            }
            finally { SharedMemoryReaderTable.PublicationStage = null; }
            for (var repeat = 0; repeat < 2; repeat++) { Verify(db, 1); db.Checkpoint(); Quiet(table); }
        }

        [OneFileTheory]
        [InlineData("uncertain")]
        [InlineData("serial")]
        [InlineData("unsupported")]
        public void Fence_with_any_other_reason_stays_for_protected_recovery(string reason)
        {
            using var files = new SharedOneFilePublicationFixture();
            var settings = files.Settings;
            settings.DurableCommits = false;
            using var engine = new SharedEngine(settings);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var table = engine.MappedReaderTable;
            var stages = new List<string>();
            var reached = false;
            db.BeginTrans().Should().BeTrue();
            db.GetCollection("docs").Update(Row(1, 1)).Should().BeTrue();
            var state = State(Core(engine));
            SharedMemoryReaderTable.PublicationStage = stage =>
            {
                lock (stages) stages.Add(stage);
                // Inside the commit's own fence, still in the tenure: a failure fence joins it.
                if (reason == "uncertain" && stage == "writer-opted-out") table.FenceUncertain();
            };
            // Another reason joins the opted-out one: a failure fence, an opted-out commit that lands
            // after the repair read its version (the serial moves), or a sync the storage refuses.
            if (reason == "uncertain")
                state.AtCrashPoint = stage => { if (stage == "opt-out-repair-before-sync") reached = true; };
            if (reason == "serial")
                state.AtCrashPoint = stage =>
                {
                    if (stage != "opt-out-repair-before-sync") return;
                    reached = true;
                    table.FenceOptedOut();
                };
            if (reason == "unsupported")
                NativeFileSync.SimulateErrno = path =>
                {
                    if (path != files.Log) return 0;
                    reached = true;
                    return 95;
                };
            try
            {
                db.Commit().Should().BeTrue();
                EndTenure(engine);
                reached.Should().Be(reason != "uncertain", "only an opted-out-only fence attempts the repair sync");
                lock (stages) stages.Should().NotContain("opt-out-repair-end");
                Fenced(table);
                files.WriteIsFree();
            }
            finally
            {
                state.AtCrashPoint = null;
                NativeFileSync.SimulateErrno = null;
                SharedMemoryReaderTable.PublicationStage = null;
            }
            // The next protected opener syncs and repairs; the acknowledged commit survives.
            for (var repeat = 0; repeat < 2; repeat++) { Verify(db, 1); db.Checkpoint(); Quiet(table); }
        }

        [OneFileFact]
        public void Long_lived_opted_out_writer_checkpoints_past_the_pragma()
        {
            using var files = new SharedOneFilePublicationFixture();
            var settings = files.Settings;
            settings.DurableCommits = false;
            using var engine = new SharedEngine(settings);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 8;
            var docs = db.GetCollection("docs");
            for (var id = 1000; id < 1160; id++) docs.Insert(Row(id, id)).AsInt32.Should().Be(id);
            // Each commit fences; the auto-checkpoint repairs that fence first, so the WAL stays near
            // the pragma instead of growing with every commit of a writer that never ends its tenure.
            (File.Exists(files.Log) ? new FileInfo(files.Log).Length : 0).Should().BeLessThan(64L * Constants.PAGE_SIZE);
            docs.Count().Should().Be(320);
            for (var id = 1000; id < 1160; id++) docs.FindById(id)["value"].AsInt32.Should().Be(id);
            docs.Find(Query.EQ("value", 0)).Count().Should().Be(160);
            db.GetCollection("sentinel").FindAll().Should().BeEquivalentTo(new[] { Row(42, 9) });
        }

        [OneFileFact]
        public void Last_opted_out_close_completes_the_data_file()
        {
            using var files = new SharedOneFilePublicationFixture();
            var settings = files.Settings;
            settings.DurableCommits = false;
            // Without linger the last Dispose is the final close (with linger see SharedLingerOptedOutLog_Tests).
            settings.SharedLinger = 0;
            using (var engine = new SharedEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
                db.GetCollection("docs").Update(Row(1, 1)).Should().BeTrue();
            // The writer repaired its opted-out fence, so the final close checkpointed and emptied the
            // WAL, as 5.0.21's close did; before, the WAL waited behind the fence for the next opener.
            (File.Exists(files.Log) ? new FileInfo(files.Log).Length : 0).Should().Be(0);
            // The data file alone holds the commit: copy it without any WAL and open the copy.
            var copy = Path.Combine(Path.GetDirectoryName(files.Filename), "alone.db");
            File.Copy(files.Filename, copy);
            using var alone = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = copy }));
            Verify(alone, 1);
        }

        [OneFileFact]
        public void Held_lease_skips_the_repair_sync_of_non_waiting_attempts()
        {
            using var files = new SharedOneFilePublicationFixture();
            var settings = files.Settings;
            settings.DurableCommits = false;
            using var engine = new SharedEngine(settings);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            using var readers = new SharedEngine(settings);
            engine.PinIdleLimit = engine.PinHoldLimit = TimeSpan.FromMinutes(10);
            var table = engine.MappedReaderTable;
            var backoff = Field<EngineSettings>(engine, "_settings").CheckpointBackoff;
            var now = Stopwatch.Frequency;
            backoff.Timestamp = () => now;
            db.CheckpointSize = 0;
            var docs = db.GetCollection("docs");
            docs.Update(Row(1, 1)).Should().BeTrue();
            // Another connection holds a reader lease; this thread's own reader pins one tenure.
            using var reader = readers.Query("docs", new Query());
            reader.Read().Should().BeTrue();
            var anchor = engine.Query("docs", new Query());
            anchor.Read().Should().BeTrue();
            docs.Update(Row(1, 2)).Should().BeTrue();
            var core = Core(engine);
            core.Should().NotBeNull();
            var syncs = 0;
            State(core).AtCrashPoint = stage =>
            {
                if (stage == "opt-out-repair-before-sync") Interlocked.Increment(ref syncs);
            };
            try
            {
                db.CheckpointSize = 1;
                // The frozen clock allows one waiting attempt: it repairs, then keeps the WAL for the leases.
                // Setting the pragma is itself a commit over the threshold; start from a clear back-off.
                backoff.Reset();
                Interlocked.Exchange(ref syncs, 0);
                var waiting = backoff.WaitingAttempts;
                docs.Update(Row(1, 3)).Should().BeTrue();
                backoff.WaitingAttempts.Should().Be(waiting + 1);
                Volatile.Read(ref syncs).Should().Be(1, "the waiting attempt repairs before its checkpoint work");

                for (var value = 4; value <= 8; value++) docs.Update(Row(1, value)).Should().BeTrue();
                Core(engine).Should().BeSameAs(core, "the commits share one tenure");
                backoff.WaitingAttempts.Should().Be(waiting + 1, "every later commit made a non-waiting attempt");
                Volatile.Read(ref syncs).Should().Be(1, "a non-waiting attempt under a visible lease skips the repair sync");
                Fenced(table);

                var seen = 1;
                while (reader.Read()) seen++;
                seen.Should().Be(160, "the held reader keeps its snapshot");
                reader.Dispose();
                anchor.Dispose();
                EndTenure(engine);
                Volatile.Read(ref syncs).Should().Be(2, "the end of the tenure repairs the fence the skips left");
            }
            finally { State(core).AtCrashPoint = null; anchor.Dispose(); }
            Quiet(table);
            for (var repeat = 0; repeat < 2; repeat++) { Verify(db, 8); db.Checkpoint(); Quiet(table); }
        }

        public static IEnumerable<object[]> RepairCuts => new[]
        {
            "opt-out-repair-before-sync", "opt-out-repair-begin", "opt-out-repair-version", "opt-out-repair-reuse",
            "recovery-cleared", "opt-out-repair-admission", "opt-out-repair-end", "writer-end"
        }.Select(cut => new object[] { cut });

        [OneFileTheory]
        [MemberData(nameof(RepairCuts))]
        public async Task Death_during_the_self_repair_recovers_the_acknowledged_commit(string cut)
        {
            using var files = new SharedOneFilePublicationFixture();
            using (var child = new MvccProcess("one-file-optout-repair", files.Filename, null, cut))
            {
                // The repair runs where the tenure ends: inside the call, or at the pin release.
                string line;
                while ((line = await child.ReadLine(TimeSpan.FromSeconds(20))) != "cut")
                    line.Should().Be("committed");
                await child.Kill(sharedFilesRemainOpen: true);
            }
            // Process death keeps the OS cache: the acknowledged opted-out commit survives every cut,
            // and two protected recoveries agree.
            using var engine = new SharedEngine(files.Settings);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var table = engine.MappedReaderTable;
            for (var repeat = 0; repeat < 2; repeat++) { Verify(db, 1); db.Checkpoint(); Quiet(table); }
        }

        [OneFileFact]
        public void A_commit_racing_the_checkpoint_repair_keeps_the_fence_and_the_WAL()
        {
            using var files = new SharedOneFilePublicationFixture();
            var settings = files.Settings;
            settings.DurableCommits = false;
            using var engine = new SharedEngine(settings);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var table = engine.MappedReaderTable;
            db.BeginTrans().Should().BeTrue();
            db.GetCollection("docs").Update(Row(1, 1)).Should().BeTrue();
            db.Commit().Should().BeTrue();
            var retained = engine.Pin;
            retained.Should().NotBeNull("a cache-only commit retains its writable core");
            Fenced(table);
            var state = State(Core(engine));
            var raced = 0;
            var stages = new List<string>();
            var log = new FileInfo(files.Log).Length;
            // An opted-out commit fences after the checkpoint's repair read its serial and version.
            state.AtCrashPoint = stage => { if (stage == "opt-out-repair-before-sync" && raced++ == 0) table.FenceOptedOut(); };
            SharedMemoryReaderTable.PublicationStage = stage => { lock (stages) stages.Add(stage); };
            try
            {
                // The writer refuses that repair, so the fenced scan refuses the checkpoint too: nothing is
                // published, backfilled or truncated, and the WAL stays behind the fence.
                engine.Checkpoint().Should().Be(0);
                raced.Should().Be(1, "the checkpoint attempted its repair");
                lock (stages) stages.Should().NotContain("opt-out-repair-end");
                Fenced(table);
                new FileInfo(files.Log).Length.Should().BeGreaterThanOrEqualTo(log, "a refused checkpoint truncates nothing");
                // The tenure end repairs with the current serial.
                retained.RequestRelease(force: false);
                retained.WaitReleased();
                Quiet(table);
            }
            finally
            {
                state.AtCrashPoint = null;
                SharedMemoryReaderTable.PublicationStage = null;
            }
            for (var repeat = 0; repeat < 2; repeat++) { Verify(db, 1); db.Checkpoint(); Quiet(table); }
        }

        private static void EndTenure(SharedEngine engine)
        {
            var pin = engine.Pin;
            if (pin == null) return;
            pin.RequestRelease(false);
            pin.WaitReleased();
        }
    }
}
#endif
