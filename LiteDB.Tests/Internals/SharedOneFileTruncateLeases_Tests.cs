#if NET8_0_OR_GREATER
using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// The reader lease is the only thing between a truncation and a reader of another process.
    /// A lease the decision can see keeps the WAL; a reader the decision cannot see has not yet
    /// read a frame and withdraws when it finds the fence moved.
    /// </summary>
    [Collection("SharedOneFilePublication")]
    public class SharedOneFileTruncateLeases_Tests
    {
        private static BsonDocument Row(int id, int value) => SharedOneFileTruncateFixture.Row(id, value);
        private static void Verify(LiteDatabase db, int first) => SharedOneFileTruncateFixture.Verify(db, first);
        private static Task<string> Ask(MvccProcess child, string command, string prefix) =>
            SharedOneFileTruncateFixture.Ask(child, command, prefix);

        [OneFileTheory]
        [InlineData("cached-status", "truncated")]
        [InlineData("lease-published", "partial:lease")]
        public async Task Remote_truncation_before_or_after_this_readers_lease_is_published(string stage, string outcome)
        {
            using var fixture = new SharedOneFileTruncateFixture();
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var writer = await fixture.Child();
            (await Ask(writer, "pragma 0", "pragma-set")).Should().BeEmpty();
            (await Ask(writer, "commit 1", "committed")).Should().BeEmpty();
            for (var i = 0; i < 3; i++) db.GetCollection("docs").FindById(160);
            engine.HasCachedSnapshot.Should().BeTrue();
            var hits = engine.CoordinatedReadHits;
            var reached = 0;
            string remote = null;
            engine.CoordinationStage = at =>
            {
                if (at != stage) return;
                engine.CoordinationStage = null;
                reached++;
                remote = Ask(writer, "checkpoint", "checkpointed:").GetAwaiter().GetResult();
            };
            db.GetCollection("docs").FindById(1).As<object>().Should().BeEquivalentTo(Row(1, 1));
            reached.Should().Be(1);
            // Before the lease: nothing protects the WAL and the reader must not use its cache.
            // After it: the lease is visible and the WAL stays; the reader still falls back,
            // because the attempt moved the fence.
            remote.Should().Be(outcome);
            engine.CoordinatedReadHits.Should().Be(hits, "a reader that raced a checkpoint attempt never reads through its cache");
            Verify(db, 1);
            (await Ask(writer, "checkpoint", "checkpointed:")).Should().BeOneOf("truncated", "nothing:gate", "none");
            Verify(db, 1);
        }

        [OneFileTheory]
        // Inside the writer's attempt: after its lease scan, and when the backfill is done and
        // only the reset is left. The reader's cache is current: nothing but the fence stops it.
        [InlineData("before-commit-lock")]
        [InlineData("before-reset-lease")]
        [InlineData("before-reclaim")]
        public async Task Reader_with_a_current_cache_is_held_off_by_the_fence_until_the_truncation_is_done(string stage)
        {
            using var fixture = new SharedOneFileTruncateFixture();
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var writer = await fixture.Child(stage);
            (await Ask(writer, "pragma 0", "pragma-set")).Should().BeEmpty();
            (await Ask(writer, "commit 1", "committed")).Should().BeEmpty();
            // A cache installed after the writer's last commit: version and epochs stay equal
            // until the truncation publishes, so a warm read is admitted unless the fence is open.
            for (var i = 0; i < 3; i++) db.GetCollection("docs").FindById(1).As<object>().Should().BeEquivalentTo(Row(1, 1));
            engine.HasCachedSnapshot.Should().BeTrue();
            var hits = engine.CoordinatedReadHits;
            db.GetCollection("docs").FindById(1).As<object>().Should().BeEquivalentTo(Row(1, 1));
            engine.CoordinatedReadHits.Should().Be(hits + 1, "the control: this cache serves a warm read while no checkpoint runs");
            hits = engine.CoordinatedReadHits;

            writer.Send("checkpoint");
            (await writer.ReadLine(TimeSpan.FromSeconds(20))).Should().Be("cut");
            // The writer has scanned the leases and found none. A reader admitted now would hold
            // a snapshot of a WAL that is about to be emptied. The structural fence is what refuses
            // it: the mapped status admits no reader until the truncation is done. (This cache also
            // fails its identity check, because the attempt runs in a new writer tenure; the fence
            // is the guard that does not depend on that.)
            engine.MappedReaderTable.Reads.TryRead(out _).Should().BeFalse(
                "the writer's structural fence is open from its lease scan until the truncation is done");
            var read = Task.Run(() =>
            {
                using var reader = engine.Query("docs", new Query());
                var rows = 0;
                var first = -1;
                while (reader.Read()) { if (rows++ == 0) first = reader.Current["value"].AsInt32; }
                return (rows, first);
            });
            read.Wait(TimeSpan.FromMilliseconds(400)).Should().BeFalse("no read is admitted between the writer's lease scan and its truncation");
            engine.CoordinatedReadHits.Should().Be(hits, "the cache was not used");
            writer.Send("continue");
            (await writer.ReadLine(TimeSpan.FromSeconds(20))).Should().Be("checkpointed:truncated");
            var (count, value) = await read.WaitAsync(TimeSpan.FromSeconds(20));
            count.Should().Be(160);
            value.Should().Be(1);
            engine.CoordinatedReadHits.Should().Be(hits, "the read ran under the main mutex, after the truncation");
            Verify(db, 1);
        }

        [OneFileTheory]
        [InlineData("read-sequence")]
        [InlineData("read-authority")]
        [InlineData("read-fields")]
        [InlineData("read-recheck")]
        [InlineData("reader-record")]
        public async Task Remote_truncation_at_every_admission_load_never_hands_out_a_removed_frame(string stage)
        {
            using var fixture = new SharedOneFileTruncateFixture();
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var writer = await fixture.Child();
            (await Ask(writer, "pragma 0", "pragma-set")).Should().BeEmpty();
            (await Ask(writer, "commit 1", "committed")).Should().BeEmpty();
            for (var i = 0; i < 3; i++) db.GetCollection("docs").FindById(160);
            engine.HasCachedSnapshot.Should().BeTrue();
            var reached = 0;
            string remote = null;
            SharedMemoryReadAdmission.AdmissionStage = at =>
            {
                if (at != stage || reached != 0) return;
                reached++;
                // A second commit moves the version too: the cached WAL index is stale in every way.
                Ask(writer, "commit 2", "committed").GetAwaiter().GetResult();
                remote = Ask(writer, "checkpoint", "checkpointed:").GetAwaiter().GetResult();
            };
            try { db.GetCollection("docs").FindById(1).As<object>().Should().BeEquivalentTo(Row(1, 2)); }
            finally { SharedMemoryReadAdmission.AdmissionStage = null; }
            reached.Should().Be(1, "the read passed the admission load at which the other process truncated");
            remote.Should().BeOneOf(new[] { "truncated", "partial:lease" }, "only a lease this reader had already published keeps the WAL");
            Verify(db, 2);
        }

        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public async Task Three_processes_whose_leases_overlap_without_a_gap_do_not_keep_the_WAL(string password)
        {
            using var fixture = new SharedOneFileTruncateFixture(password) { Drain = 30000 };
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            var readers = new[] { await fixture.Child(), await fixture.Child(), await fixture.Child() };
            foreach (var reader in readers) (await Ask(reader, "hold", "holding:")).Should().Be("0");
            db.GetCollection("docs").Update(Row(1, 6));
            engine.MappedReaderTable.LiveVersions().Should().NotBeEmpty();
            var waits = 0;
            Task<string> again = null;
            var early = false;
            fixture.Stage = stage =>
            {
                if (stage != "drain-wait") return;
                switch (waits++)
                {
                    case 0:
                        // The first reader ends its read and at once starts the next one. Without the
                        // fence its new lease would overlap the two that are still held, for ever.
                        Ask(readers[0], "release", "released:").GetAwaiter().GetResult().Should().Be("160");
                        readers[0].Send("hold");
                        again = readers[0].ReadLine(TimeSpan.FromSeconds(30));
                        early = again.Wait(TimeSpan.FromMilliseconds(200));
                        break;
                    case 1: Ask(readers[1], "release", "released:").GetAwaiter().GetResult().Should().Be("160"); break;
                    case 2: Ask(readers[2], "release", "released:").GetAwaiter().GetResult().Should().Be("160"); break;
                }
            };
            fixture.Checkpoint(db).Should().Be("truncated");
            fixture.Stage = null;
            waits.Should().BeGreaterOrEqualTo(3);
            early.Should().BeFalse("the fence admits no new lease while the attempt waits for the visible ones");
            (await again).Should().Be("holding:6", "the read that started during the wait runs after the truncation and sees the commit");
            fixture.LogLength.Should().Be(fixture.EmptyLength);
            (await Ask(readers[0], "release", "released:")).Should().Be("160");
            Verify(db, 6);
        }

        [OneFileFact]
        public async Task Waiting_writer_that_holds_an_open_cursor_delays_one_attempt_and_no_more()
        {
            using var fixture = new SharedOneFileTruncateFixture { Drain = 300 };
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            var other = await fixture.Child();
            (await Ask(other, "hold", "holding:")).Should().Be("0");
            db.GetCollection("docs").Update(Row(1, 4));
            var waits = 0;
            Task<string> write = null;
            fixture.Stage = stage =>
            {
                if (stage != "drain-wait" || waits++ != 0) return;
                // The lease holder now waits for the writer tenure itself: its cursor cannot end
                // before this checkpoint does. The deadline, not the cursor, ends the wait.
                other.Send("commit 5");
                write = other.ReadLine(TimeSpan.FromSeconds(30));
            };
            fixture.Checkpoint(db).Should().Be("partial:lease");
            fixture.Stage = null;
            waits.Should().BeGreaterThan(0);
            (await write).Should().Be("committed", "the waiting writer gets its turn after the attempt gave up");
            Verify(db, 5);
            (await Ask(other, "release", "released:")).Should().Be("160", "its own cursor kept the snapshot it opened");
            fixture.Checkpoint(db).Should().Be("truncated");
            Verify(db, 5);
        }

        [OneFileTheory]
        [InlineData(null, false)] [InlineData(null, true)]
        [InlineData("secret", false)] [InlineData("secret", true)]
        public async Task Remote_checkpoint_next_to_a_lease_holder_stays_partial_and_invalidates_this_cache(string password, bool legacy)
        {
            using var fixture = new SharedOneFileTruncateFixture(password, legacy);
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var writer = await fixture.Child();
            var holder = await fixture.Child();
            (await Ask(writer, "pragma 0", "pragma-set")).Should().BeEmpty();
            (await Ask(holder, "hold", "holding:")).Should().Be("0");
            long previousVersion = -1;
            for (var value = 1; value <= 4; value++)
            {
                SpinWait.SpinUntil(() =>
                {
                    db.GetCollection("docs").FindById(1).As<object>().Should().BeEquivalentTo(Row(1, value - 1));
                    return engine.HasCachedSnapshot;
                }, TimeSpan.FromSeconds(5)).Should().BeTrue("a stable cache must be installed before the remote checkpoint");
                var cached = engine.MappedReaderTable.ReadCache.Snapshot;
                cached.Status.Version.Should().BeGreaterThan(previousVersion, "the WAL was kept: versions only grow");
                previousVersion = cached.Status.Version;
                (await Ask(writer, "commit " + value, "committed")).Should().BeEmpty();
                // The third process's lease keeps this checkpoint partial: superseded frames
                // are reclaimed next to this cached reader, the WAL itself stays.
                (await Ask(writer, "checkpoint", "checkpointed:")).Should().Be("partial:lease");
                fixture.LogLength.Should().BeGreaterThan(fixture.EmptyLength);
                Verify(db, value);
                engine.MappedReaderTable.ReadCache.Snapshot.Should().NotBeSameAs(cached);
            }
            (await Ask(holder, "release", "released:")).Should().Be("160");
            (await Ask(writer, "checkpoint", "checkpointed:")).Should().Be("truncated");
            Verify(db, 4);
        }

        [OneFileTheory]
        // Below the threshold the attach leaves the WAL and the snapshot reads through it. At the
        // threshold the attach's validation open closes with a checkpoint before any lease exists:
        // the WAL is emptied next to this process and the snapshot reads the data file only, so
        // a checkpoint next to its lease has nothing it may copy (every WAL version is newer).
        [InlineData(false, "partial:lease")]
        [InlineData(true, "nothing:lease")]
        public async Task Reader_attaching_at_the_close_threshold_empties_the_WAL_and_its_lease_keeps_only_later_commits(
            bool atThreshold, string outcome)
        {
            using var fixture = new SharedOneFileTruncateFixture();
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            // The default checkpoint size (1000 pages) keeps every commit here out of the data file.
            // One page below the threshold the file is already as long as the threshold's pages.
            const int value = 2;
            var pages = SharedEngine.CLOSE_CHECKPOINT_PAGES - (atThreshold ? 0 : 1);
            db.GetCollection("docs").Update(Row(1, 1));
            db.GetCollection("docs").Update(Row(1, value));
            // A new value writes 4 or 5 pages, as the random height of its index node decides. The same
            // value again writes one, so the log stops at exactly the page that decides.
            for (var i = 0; i < pages && fixture.LogPages < pages; i++) db.GetCollection("docs").Update(Row(1, value));
            fixture.LogPages.Should().Be(pages);
            fixture.LogLength.Should().BeGreaterOrEqualTo((long)SharedEngine.CLOSE_CHECKPOINT_PAGES * Constants.PAGE_SIZE);

            var holder = await fixture.Child();
            if (atThreshold) fixture.LogLength.Should().Be(fixture.EmptyLength, "the attach's close checkpoint found no lease and emptied the WAL");
            else fixture.LogLength.Should().BeGreaterThan(fixture.EmptyLength, "below the threshold the attach's close does not checkpoint");
            (await Ask(holder, "hold", "holding:")).Should().Be(value.ToString());
            db.GetCollection("docs").Update(Row(1, value + 1));
            fixture.Checkpoint(db).Should().Be(outcome);
            fixture.LogLength.Should().BeGreaterThan(fixture.EmptyLength, "the commit after the snapshot stays in the WAL while the lease lives");
            Verify(db, value + 1);
            (await Ask(holder, "release", "released:")).Should().Be("160", "the snapshot read on unchanged");
            // Progress the lease only delayed: once it ends, the WAL is emptied.
            fixture.Checkpoint(db).Should().Be("truncated");
            fixture.LogLength.Should().Be(fixture.EmptyLength);
            Verify(db, value + 1);
        }

        [OneFileFact]
        public async Task Stopped_reader_keeps_the_WAL_while_it_holds_a_lease_and_reads_on_after_it_resumes()
        {
            using var fixture = new SharedOneFileTruncateFixture();
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            var reader = await fixture.Child();
            (await Ask(reader, "hold", "holding:")).Should().Be("0");
            db.GetCollection("docs").Update(Row(1, 8));
            SharedProcessSignals.Stop(reader.ProcessId);
            try
            {
                // A stopped process is alive: its lease counts for as long as the process exists.
                fixture.Checkpoint(db).Should().Be("partial:lease");
                fixture.LogLength.Should().BeGreaterThan(0);
            }
            finally { SharedProcessSignals.Resume(reader.ProcessId); }
            (await Ask(reader, "release", "released:")).Should().Be("160");
            // Stopped again without a lease, across a truncation: only its cache is stale.
            (await Ask(reader, "read", "value:")).Should().Be("8");
            SharedProcessSignals.Stop(reader.ProcessId);
            try
            {
                db.GetCollection("docs").Update(Row(1, 9));
                fixture.Checkpoint(db).Should().Be("truncated");
            }
            finally { SharedProcessSignals.Resume(reader.ProcessId); }
            (await Ask(reader, "read", "value:")).Should().Be("9");
            Verify(db, 9);
        }
    }
}
#endif
