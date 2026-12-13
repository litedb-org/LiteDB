#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.IO;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// What still leaves the data file incomplete under the fix-round rule (review r-linger-onp5): a
    /// writable process that may still write, which the step never checkpoints next to, and nothing
    /// in Dispose waiting longer than the one reacquisition's bound. Plus the review's cheap gaps K3/K5.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerWritableLeaverBound_Tests : SharedLingerDutyFixture
    {
        private static readonly TimeSpan Slack = SharedLingerIdleCheckpoint_Tests.ReacquireSlack;

        private void Seed(string password = null)
        {
            using var seed = new LiteDatabase(Connection(0, password: password));
            seed.GetCollection("docs").Insert(Row(1));
        }

        // A writable process A that is attached and in use may still write: the writer's step is not
        // attempted next to it (no checkpoint next to a possible writer, no reacquisition, no wait), the
        // lapse is reported with its reason, and the duty is A's when it leaves.
        [OneFileFact]
        public void Active_writable_peer_blocks_the_step_and_the_lapse_is_reported_without_waiting()
        {
            Seed();
            var events = Listen();
            var r = StartPeer(Lingering);
            r.Do("open:ro");
            r.Do("read");
            var a = StartPeer(Lingering);
            a.Do("open");
            a.Do("read");
            var elapsed = new Stopwatch();
            var stages = IdleStages(() =>
            {
                var db = new LiteDatabase(Connection(Lingering));
                db.GetCollection("docs").Insert(Row(2));
                elapsed.Start();
                db.Dispose();
                elapsed.Stop();
            });
            stages.Should().Equal("skip:peer");
            elapsed.Elapsed.Should().BeLessThan(SharedEngine.IdleReacquireBound + Slack, "the step waits for nothing next to an active writer");
            events.Skips(Filename).Should().Equal(SharedIdleSkip.PeerAttached);
            LogEmpty.Should().BeFalse();
            DataFileAlone().Should().Equal("1=saved");
            a.Do("close");
            a.Seen("idle").Should().Contain("checkpointed");
            a.Exit();
            DataFileAlone().Should().Equal("1=saved", "2=saved");
            r.Do("close");
            r.Exit();
        }

        // The writer lost its tenure to a read-only peer's read; a writable process takes the writer
        // (an explicit transaction) between the step's check and its reacquisition. The one attempt
        // gives up at its bound, Dispose returns, and the lapse is reported as no-tenure.
        [OneFileFact]
        public void Writable_peer_that_takes_main_first_bounds_the_reacquisition()
        {
            Seed();
            var events = Listen();
            var r = StartPeer(Lingering);
            r.Do("open:ro");
            r.Do("read");
            var a = StartPeer(Lingering);
            var elapsed = new Stopwatch();
            var stages = IdleStages(() =>
            {
                var db = new LiteDatabase(Connection(Lingering));
                db.GetCollection("docs").Insert(Row(2));
                r.Do("read").Should().Be("read:2");
                db.Dispose();
                elapsed.Stop();
            }, stage =>
            {
                if (stage != "due") return;
                a.Do("open");
                a.Do("begin");
                elapsed.Start();
            });
            stages.Should().Equal("due", "reacquire", "reacquire-timeout", "skip:no-tenure");
            SharedEngine.LastReacquireWait.Should().BeGreaterThanOrEqualTo(SharedEngine.IdleReacquireBound - TimeSpan.FromMilliseconds(30));
            SharedEngine.LastReacquireWait.Should().BeLessThan(SharedEngine.IdleReacquireBound + Slack, "one attempt, bounded");
            elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "Dispose waits for nobody beyond the bound");
            events.Skips(Filename).Should().Equal(SharedIdleSkip.NoTenureNotAlone);
            DataFileAlone().Should().Equal("1=saved");
            a.Do("rollback");
            a.Do("close");
            a.Exit();
            DataFileAlone().Should().Equal("1=saved", "2=saved");
            r.Do("close");
            r.Exit();
        }

        // K3: a participant opened with read-only storage only (not ReadOnly) has read-only access too.
        [OneFileFact]
        public void Read_only_storage_alone_publishes_read_only_access()
        {
            Seed();
            using var engine = new SharedEngine(new EngineSettings
                { Filename = Filename, SharedOneFile = true, SharedLinger = Lingering, ReadOnlyStorage = true });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            Docs(db).Should().Equal("1=saved");
            var table = engine.MappedReaderTable;
            table.Authority.Map.Load(table.Authority.Block + SharedMemoryLayout.ReadOnlyAccess).Should().Be(1);
        }

        // K5: an encrypted WAL emptied next to an attached process keeps its preamble; by WAL truncation's
        // one definition it is empty, so a later writable leaver's step stops at its file check.
        [OneFileFact]
        public void Emptied_encrypted_log_with_its_preamble_is_empty_for_the_step()
        {
            const string password = "linger-k5";
            Seed(password);
            var r = StartPeer(Lingering, password);
            r.Do("open:ro");
            r.Do("read");
            IdleStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering, password: password));
                db.GetCollection("docs").Insert(Row(2));
            }).Should().Equal("due", "entered", "checkpointed");
            new FileInfo(Log).Length.Should().Be(Constants.PAGE_SIZE, "the name and its preamble stay while R is attached");
            IdleStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering, password: password));
                Docs(db).Should().Equal("1=saved", "2=saved");
            }).Should().Equal("skip:log-empty");
            r.Do("close");
            r.Exit();
        }
    }
}
#endif
