#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Under a reader lease that stays, a commit over the threshold still tries at once (that try
    /// is what truncates as soon as the lease is gone), while the waiting attempts, which stall
    /// the committer and every new reader, follow their own cost. Commits that opted out of
    /// durability do not pay the fence repair's WAL sync for a try the lease refuses (AS2-PERF-01).
    /// </summary>
    public class SharedOneFileTruncateBackoff_Tests
    {
        private static long Ticks(int milliseconds) => milliseconds * Stopwatch.Frequency / 1000;

        [OneFileTheory]
        [InlineData(true, 1, 1, 2)]
        // Today's rule knows only its delay: 50 ms after the first attempt began, doubling.
        [InlineData(false, 2, 3, 4)]
        public void Waiting_attempts_under_a_held_lease_follow_their_cost(bool on, int atOnce, int afterHalfASecond, int afterNineTenths)
        {
            using var fixture = new SharedOneFileTruncateFixture();
            var engine = fixture.Open(on);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var readers = fixture.Open(on);
            var settings = (EngineSettings)typeof(SharedEngine)
                .GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
            var backoff = settings.CheckpointBackoff;
            var now = Stopwatch.Frequency;
            backoff.Timestamp = () => now;
            db.CheckpointSize = 0;
            db.GetCollection("docs").Update(SharedOneFileTruncateFixture.Row(1, 1));
            using var reader = readers.Query("docs", new Query());
            reader.Read().Should().BeTrue();
            db.CheckpointSize = 1;
            // Setting the pragma is itself a commit over the threshold; start from a clear back-off.
            backoff.Reset();
            var before = backoff.WaitingAttempts;
            int Attempts() => backoff.WaitingAttempts - before;
            var value = 1;
            void Commit() => db.GetCollection("docs").Update(SharedOneFileTruncateFixture.Row(1, ++value));

            // The first commit over the threshold makes the waiting attempt; it takes 100 ms.
            var charged = false;
            fixture.Stage = stage =>
            {
                if (stage != "before-commit-lock" || charged) return;
                charged = true;
                now += Ticks(100);
            };
            lock (fixture.Outcomes) fixture.Outcomes.Clear();
            Commit();
            Attempts().Should().Be(1);
            charged.Should().BeTrue();

            for (var i = 0; i < 5; i++) Commit();
            Attempts().Should().Be(atOnce, "following cost, no commit waits for 900 ms after an attempt that took 100 ms");
            lock (fixture.Outcomes) fixture.Outcomes.Count(outcome => outcome == "refused:lease").Should().Be(6 - atOnce,
                "every commit over the threshold still tries without waiting: that try truncates once the lease is gone");

            now += Ticks(500);
            Commit();
            Attempts().Should().Be(afterHalfASecond);
            now += Ticks(400);
            Commit();
            Attempts().Should().Be(afterNineTenths);

            var seen = 1;
            while (reader.Read()) seen++;
            seen.Should().Be(160, "the held reader keeps its snapshot through every attempt");
            reader.Dispose();
            fixture.Stage = null;
            lock (fixture.Outcomes) fixture.Outcomes.Clear();
            Commit();
            lock (fixture.Outcomes) fixture.Outcomes.Last().Should().Be("truncated", "without the lease the next commit truncates, back-off or not");
            SharedOneFileTruncateFixture.Verify(db, value);
        }

        [OneFileFact]
        public void Opted_out_commits_under_a_held_lease_skip_the_repair_sync_and_truncate_after_release()
        {
            using var fixture = new SharedOneFileTruncateFixture { DurableCommits = false };
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var readers = fixture.Open();
            engine.PinIdleLimit = engine.PinHoldLimit = TimeSpan.FromMinutes(10);
            var settings = (EngineSettings)typeof(SharedEngine)
                .GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
            var backoff = settings.CheckpointBackoff;
            var now = Stopwatch.Frequency;
            backoff.Timestamp = () => now;
            db.CheckpointSize = 0;
            var value = 1;
            void Commit() => db.GetCollection("docs").Update(SharedOneFileTruncateFixture.Row(1, ++value)).Should().BeTrue();
            Commit();
            using var reader = readers.Query("docs", new Query());
            reader.Read().Should().BeTrue();
            // This thread's own reader keeps one writer tenure across the commits, so no tenure-end
            // repair hides a per-commit one.
            var anchor = engine.Query("sentinel", new Query());
            anchor.Read().Should().BeTrue();
            Commit();
            var core = SharedOneFilePublicationFixture.Core(engine);
            core.Should().NotBeNull();
            var syncs = 0;
            SharedOneFilePublicationFixture.State(core).AtCrashPoint = stage =>
            {
                if (stage == "opt-out-repair-before-sync") Interlocked.Increment(ref syncs);
            };
            try
            {
                db.CheckpointSize = 1;
                // Setting the pragma is itself a commit over the threshold; start from a clear back-off.
                backoff.Reset();
                Interlocked.Exchange(ref syncs, 0);
                var before = backoff.WaitingAttempts;
                Commit();
                backoff.WaitingAttempts.Should().Be(before + 1);
                Volatile.Read(ref syncs).Should().Be(1, "the waiting attempt repairs before it scans the leases");

                lock (fixture.Outcomes) fixture.Outcomes.Clear();
                for (var i = 0; i < 5; i++) Commit();
                SharedOneFilePublicationFixture.Core(engine).Should().BeSameAs(core, "the commits share one tenure");
                backoff.WaitingAttempts.Should().Be(before + 1, "the frozen clock allows no second waiting attempt");
                lock (fixture.Outcomes) fixture.Outcomes.Should().Equal(Enumerable.Repeat("refused:lease", 5));
                Volatile.Read(ref syncs).Should().Be(1, "a try the lease refuses must not sync the WAL to repair the fence");
                SharedOneFilePublicationFixture.Fenced(engine.MappedReaderTable);

                var seen = 1;
                while (reader.Read()) seen++;
                seen.Should().Be(160, "the held reader keeps its snapshot through every attempt");
                reader.Dispose();
                lock (fixture.Outcomes) fixture.Outcomes.Clear();
                Commit();
                Volatile.Read(ref syncs).Should().Be(2, "without the lease the next commit repairs before it truncates");
                lock (fixture.Outcomes) fixture.Outcomes.Last().Should().Be("truncated", "the release is followed by a prompt truncation");
                fixture.LogLength.Should().BeLessOrEqualTo(fixture.EmptyLength + Constants.PAGE_SIZE * 8);
            }
            finally
            {
                SharedOneFilePublicationFixture.State(core).AtCrashPoint = null;
                anchor.Dispose();
            }
            SharedOneFileTruncateFixture.Verify(db, value);
        }
    }
}
#endif
