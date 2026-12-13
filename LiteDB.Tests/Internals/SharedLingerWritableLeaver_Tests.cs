#if NET8_0_OR_GREATER
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Review r-linger-onp5 F1-F3, as regression tests of the rule of the fix round (orchestrator
    /// decision under the owner's delegation): any writable leaver whose -log is not empty completes
    /// the data file when every other attached process is read-only or idle, whether or not it
    /// committed itself, and a tenure lost to such a peer's read is taken again once, bounded. Each
    /// test asserts what the data file alone holds once the last writable leaver's Dispose returned.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerWritableLeaver_Tests : SharedLingerDutyFixture
    {
        // The default protocol (no SharedOneFile override): read-only and writable connections share one participant.
        private ConnectionString Default(bool readOnly) => new ConnectionString
            { Filename = Filename, Connection = ConnectionType.Shared, SharedLinger = Lingering, ReadOnly = readOnly };

        private void Seed()
        {
            using var seed = new LiteDatabase(Connection(0));
            seed.GetCollection("docs").Insert(Row(1));
        }

        // P1 (F2): the writer leaves while a writable process A that never commits is in use, next to a
        // read-only process R. A, the last writable leaver, completes the data file.
        [OneFileFact]
        public void Writable_process_that_never_committed_completes_the_file_when_it_leaves_last()
        {
            Seed();
            var events = Listen();
            var r = StartPeer(Lingering);
            r.Do("open:ro");
            r.Do("read");
            var a = StartPeer(Lingering);
            a.Do("open");
            a.Do("read");
            IdleStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering));
                db.GetCollection("docs").Insert(Row(2));
            }).Should().Equal(new[] { "skip:peer" }, "A may still write");
            events.Skips(Filename).Should().Equal(SharedIdleSkip.PeerAttached);
            DataFileAlone().Should().Equal("1=saved");
            a.Do("close");
            a.Seen("idle").Should().Contain("checkpointed");
            a.Exit();
            DataFileAlone().Should().Equal(new[] { "1=saved", "2=saved" }, "the last writable leaver's Dispose returned");
            r.Do("close");
            r.Exit();
        }

        // P2 (F3): two writers dispose together next to a read-only process R. W2 is held at its decision
        // (it saw W1 in use) while W1 disposes; W1 sees W2 leaving and completes the data file.
        [OneFileFact]
        public void Two_writers_that_dispose_together_next_to_a_read_only_process_complete_the_file()
        {
            Seed();
            var events = Listen();
            var r = StartPeer(Lingering);
            r.Do("open:ro");
            r.Do("read");
            var w2 = StartPeer(Lingering);
            var w1 = new LiteDatabase(Connection(Lingering));
            w1.GetCollection("docs").Insert(Row(2));
            w2.Do("open");
            w2.Do("write:3");
            w2.Do("hold:idle:skip:peer");
            w2.Send("close");
            w2.Reply("at:skip:peer");
            // W2 wrote after W1, so W1 takes the tenure back; W2's idle pin hands it over.
            IdleStages(() => w1.Dispose()).Should().Equal("due", "reacquire", "entered", "checkpointed");
            DataFileAlone().Should().Equal(new[] { "1=saved", "2=saved", "3=peer" }, "W1's Dispose returned");
            w2.Send("go");
            w2.Reply("closed:");
            w2.Exit();
            DataFileAlone().Should().Equal(new[] { "1=saved", "2=saved", "3=peer" }, "both writable leavers' Dispose returned");
            events.Skips(Filename).Should().BeEmpty();
            r.Do("close");
            r.Exit();
        }

        // Q1 (review r-linger-onp5-round2 G1): in a writable process whose LAST connection is read-only (the
        // default protocol shares one participant), the last WRITABLE connection to leave runs the step with
        // its own tenure and core; the read-only connection that leaves after it writes nothing.
        [OneFileFact]
        public void Last_writable_connection_completes_the_file_while_a_read_only_one_of_its_process_remains()
        {
            Seed();
            var events = Listen();
            var r = StartPeer(Lingering);
            r.Do("open:ro");
            r.Do("read");
            var ro = new LiteDatabase(Default(readOnly: true));
            Docs(ro).Should().Equal("1=saved");
            var table = Engine(ro).MappedReaderTable;
            table.Should().NotBeNull("the default protocol selects the mapped participant here");
            var w = new LiteDatabase(Default(readOnly: false));
            Engine(w).MappedReaderTable.Should().BeSameAs(table);
            w.GetCollection("docs").Insert(Row(2));
            IdleStages(() => w.Dispose()).Should().Equal("due", "entered", "checkpointed");
            DataFileAlone().Should().Equal(new[] { "1=saved", "2=saved" }, "the last writable connection's Dispose returned");
            table.Closed.Should().BeFalse("the read-only connection still holds the participant");
            IdleStages(() => ro.Dispose()).Should().Equal("skip:not-due");
            DataFileAlone().Should().Equal("1=saved", "2=saved");
            events.Skips(Filename).Should().BeEmpty();
            r.Do("close");
            r.Exit();
        }

        // Review r-linger-g1 F1: after A's last writable connection ran the step, a READ-ONLY connection of A
        // attaches. A stays leaving (it has no writable connection), so writable process B, which commits and
        // leaves next to the read-only R and A, completes the data file instead of skipping with peer-attached.
        [OneFileFact]
        public void Read_only_connection_that_attaches_after_the_step_keeps_its_process_leaving()
        {
            Seed();
            var events = Listen();
            var r = StartPeer(Lingering);
            r.Do("open:ro");
            r.Do("read");
            var ro1 = new LiteDatabase(Default(readOnly: true));
            Docs(ro1).Should().Equal("1=saved");
            var w = new LiteDatabase(Default(readOnly: false));
            w.GetCollection("docs").Insert(Row(2));
            IdleStages(() => w.Dispose()).Should().Equal("due", "entered", "checkpointed");
            var b = StartPeer(Lingering);
            b.Do("open");
            b.Do("write:3");
            var ro2 = new LiteDatabase(Default(readOnly: true));
            Docs(ro2).Should().HaveCount(3);
            b.Do("close");
            b.Seen("idle").Should().Contain("checkpointed", "A has no writable connection left: B is the last writable leaver");
            b.Exit();
            DataFileAlone().Should().Equal(new[] { "1=saved", "2=saved", "3=peer" }, "B's Dispose returned");
            ro2.Dispose();
            ro1.Dispose();
            events.Skips(Filename).Should().BeEmpty("nothing is missing from the data file");
            r.Do("close");
            r.Exit();
            DataFileAlone().Should().Equal("1=saved", "2=saved", "3=peer");
        }

        // P3 (F1): a read-only process reads after the writer's commit while the writer is still open.
        // Its read takes main, so the writer's tenure ends; the writer takes it again at Dispose.
        [OneFileTheory]
        [InlineData(1)]
        [InlineData(5)]
        public void Read_only_reads_after_the_commit_do_not_leave_the_file_incomplete(int reads)
        {
            Seed();
            var events = Listen();
            var r = StartPeer(Lingering);
            r.Do("open:ro");
            r.Do("read");
            var stages = IdleStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering));
                db.GetCollection("docs").Insert(Row(2));
                for (var i = 0; i < reads; i++) r.Do("read").Should().Be("read:2");
            });
            // The tenure went to R's read; Dispose took it back once, within its bound.
            stages.Should().Equal("due", "reacquire", "entered", "checkpointed");
            DataFileAlone().Should().Equal(new[] { "1=saved", "2=saved" }, "the last writable leaver's Dispose returned");
            events.Skips(Filename).Should().BeEmpty();
            r.Do("close");
            r.Exit();
        }
    }
}
#endif
