#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
        private static readonly TimeSpan Limit = SharedLingerIdleCheckpoint_Tests.ReacquireLimit;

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
            elapsed.Elapsed.Should().BeLessThan(Limit, "the step waits for nothing next to an active writer");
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
        // gives up at its bound, Dispose returns, and the lapse is reported as no-tenure. With a wait budget of
        // the caller's own around Dispose (30 s), the attempt keeps its own 250 ms (mutant E).
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Writable_peer_that_takes_main_first_bounds_the_reacquisition(bool outerBudget)
        {
            SharedEngine.IdleReacquireBound.Should().Be(TimeSpan.FromMilliseconds(250));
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
                using (outerBudget ? new TransactionWaitBudget(TimeSpan.FromSeconds(30)) : null) db.Dispose();
                elapsed.Stop();
            }, stage =>
            {
                if (stage != "due") return;
                a.Do("open");
                a.Do("begin");
                elapsed.Start();
            });
            stages.Should().Equal("due", "reacquire", "reacquire-timeout", "skip:no-tenure");
            SharedEngine.LastReacquireWait.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(200));
            SharedEngine.LastReacquireWait.Should().BeLessThan(Limit, "one attempt, bounded at 250 ms");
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

        // Q2 (review r-linger-onp5-round2 G2): a read-only process holds a lease on the version before the commit.
        // The step runs, the data file misses the commit, and the reason says so: lease-held, not
        // sweep-owned-by-other. The read-only process never completes it; the next writable open does.
        [OneFileFact]
        public void Held_lease_is_reported_as_lease_held()
        {
            Seed();
            using (var seed = new LiteDatabase(Connection(0)))
                seed.GetCollection("bulk").InsertBulk(System.Linq.Enumerable.Range(1, 150).Select(id => Row(id, "bulk")));
            var events = Listen();
            var r = StartPeer(Lingering);
            r.Do("open:ro");
            r.Do("read");
            r.Do("lease");
            IdleStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering));
                db.GetCollection("docs").Insert(Row(2));
            }).Should().Equal("due", "entered", "checkpointed");
            DataFileAlone().Should().Equal("1=saved");
            events.Skips(Filename).Should().Equal(SharedIdleSkip.LeaseHeld);
            r.Do("unlease");
            r.Do("close");
            r.Exit();
            DataFileAlone().Should().Equal(new[] { "1=saved" }, "the read-only process writes nothing");
            using (var next = new LiteDatabase(Connection(0))) Docs(next).Should().Equal("1=saved", "2=saved");
            DataFileAlone().Should().Equal("1=saved", "2=saved");
        }

        // Q4 (G3): the active writable peer has shared linger=0. The writer skips with peer-attached, and that
        // peer runs no step when it leaves: a lapse until the next writable open (an older build behaves alike).
        [OneFileFact]
        public void Writable_peer_without_linger_leaves_the_lapse_to_the_next_writable_open()
        {
            Seed();
            var events = Listen();
            var r = StartPeer(Lingering);
            r.Do("open:ro");
            r.Do("read");
            var a = StartPeer(0);
            a.Do("open");
            a.Do("read");
            IdleStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering));
                db.GetCollection("docs").Insert(Row(2));
            }).Should().Equal("skip:peer");
            events.Skips(Filename).Should().Equal(SharedIdleSkip.PeerAttached);
            a.Do("close");
            a.Seen("idle").Should().BeEmpty("shared linger=0: nothing of the step exists");
            a.Exit();
            DataFileAlone().Should().Equal(new[] { "1=saved" }, "both writable processes left; the lapse stays");
            LogEmpty.Should().BeFalse();
            r.Do("close");
            r.Exit();
            using (var next = new LiteDatabase(Connection(0))) Docs(next).Should().Equal("1=saved", "2=saved");
        }

        // A writable leaver that never committed still reports its lapse with the true reason (mutant J): here an
        // active writable peer committed, so the duty is not this process's to complete, and it says why.
        [OneFileFact]
        public void Writable_leaver_that_never_committed_reports_its_lapse()
        {
            Seed();
            var events = Listen();
            var a = StartPeer(Lingering);
            a.Do("open");
            a.Do("write:2");
            IdleStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering));
                Docs(db).Should().Equal("1=saved", "2=peer");
            }).Should().Equal("skip:peer");
            events.Skips(Filename).Should().Equal(SharedIdleSkip.PeerAttached);
            a.Do("close");
            a.Exit();
            DataFileAlone().Should().Equal("1=saved", "2=peer");
        }

        // Review r-linger-g1 F2: CHECKPOINT = 0 next to an attached read-only process. The step stops at the pragma
        // and the close reports checkpoint-disabled, not not-attempted.
        [OneFileFact]
        public void Checkpoint_pragma_zero_next_to_a_peer_is_reported_as_checkpoint_disabled()
        {
            Seed();
            var events = Listen();
            var r = StartPeer(Lingering);
            r.Do("open:ro");
            r.Do("read");
            IdleStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering));
                db.CheckpointSize = 0;
                db.GetCollection("docs").Insert(Row(2));
            }).Should().Equal("due", "entered", "skip:disabled");
            LogEmpty.Should().BeFalse();
            events.Skips(Filename).Should().Equal(SharedIdleSkip.CheckpointDisabled);
            r.Do("close");
            r.Exit();
        }

        // Review r-linger-g1 (mutant M2): a read-only connection that leaves after the process's last writable
        // connection keeps that connection's decision; the close reports it, not not-attempted.
        [OneFileFact]
        public void Read_only_connection_leaving_last_keeps_the_writable_leavers_reason()
        {
            Seed();
            var events = Listen();
            var a = StartPeer(Lingering);
            a.Do("open");
            a.Do("read");
            ConnectionString Default(bool readOnly) => new ConnectionString
                { Filename = Filename, Connection = ConnectionType.Shared, SharedLinger = Lingering, ReadOnly = readOnly };
            var ro = new LiteDatabase(Default(readOnly: true));
            Docs(ro).Should().Equal("1=saved");
            var w = new LiteDatabase(Default(readOnly: false));
            w.GetCollection("docs").Insert(Row(2));
            IdleStages(() => w.Dispose()).Should().Equal("skip:peer");
            events.Skips(Filename).Should().BeEmpty("the read-only connection still holds the participant");
            IdleStages(() => ro.Dispose()).Should().Equal("skip:not-due");
            events.Skips(Filename).Should().Equal(SharedIdleSkip.PeerAttached);
            a.Do("close");
            a.Exit();
            DataFileAlone().Should().Equal("1=saved", "2=saved");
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
