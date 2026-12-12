#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Shared linger slice S3b (design v2.3 sections 3.2, 3.5, 5.3; tests P6, P7, C2, C4): an idle
    /// participant leaves at the first tick after another process moved the content words, and the
    /// last writable process checkpoints next to peers that are all idle. Ticks are real; a test
    /// holds this process's ticker at the evaluation of one participant to force an order.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerRemoteCommit_Tests : SharedLingerDutyFixture
    {
        public override void Dispose()
        {
            SharedIdleTicker.TickerStage = null;
            base.Dispose();
        }

        private void Seed()
        {
            using var db = new LiteDatabase(Connection(0));
            db.GetCollection("docs").Insert(Row(1));
        }

        /// <summary>A read request on a writable connection: its participant lingers.</summary>
        private SharedMemoryReaderTable IdleTable()
        {
            SharedMemoryReaderTable table;
            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                Docs(db).Should().Contain("1=saved");
                table = Engine(db).MappedReaderTable;
            }
            table.Idle.Should().BeTrue();
            return table;
        }

        // C2, asserted from S3b: a stamp voided by another process's commit drains within one tick,
        // without any use. That process has left; the drain is coordinated, alone, and empties the WAL.
        [OneFileFact]
        public async Task Stamp_voided_by_a_remote_commit_drains_within_one_tick()
        {
            Seed();
            var table = IdleTable();
            var final = new List<string>();
            using (var hold = new SharedLingerTickHold(table))
            {
                // Linger 0: its final close is not alone (we are attached), so its commit stays in the WAL.
                await MvccProcess.Run("one-file-linger-change", Filename, null);
                LogEmpty.Should().BeFalse("the writer could not truncate next to the idle participant");
                table.Idle.Should().BeTrue("no tick has evaluated it since the commit");
                SharedMemoryFinalClose.FinalCloseStage = stage => { lock (final) final.Add(stage); };
                hold.Release();
                SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue("the content words moved");
                hold.QueuedAt.Should().Be(1, "the first tick after the commit drains it");
            }
            SharedMemoryFinalClose.FinalCloseStage = null;
            lock (final) final.Should().Contain("write", "a coordinated drain finishes the other process's commits");
            LogEmpty.Should().BeTrue("the drain was the last to leave and emptied the WAL");
            DataFileAlone().Should().Equal("1=changed");
        }

        // P6: another process commits while we are idle and stays attached. We drain within one
        // tick (not alone, so the WAL stays its duty); its commits are visible on our next open.
        [OneFileFact]
        public void Commit_elsewhere_while_idle_drains_within_one_tick_and_is_seen_on_the_next_open()
        {
            Seed();
            var table = IdleTable();
            var peer = StartPeer(Lingering);
            using (var hold = new SharedLingerTickHold(table))
            {
                peer.Do("open");
                peer.Do("write:2");
                table.Idle.Should().BeTrue();
                hold.Release();
                SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue("the content words moved");
                hold.QueuedAt.Should().Be(1, "the first tick after the commit drains it");
            }
            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                Engine(db).MappedReaderTable.Should().NotBeSameAs(table);
                Docs(db).Should().Equal("1=saved", "2=peer");
            }
            peer.Do("close");
            peer.Exit();
            LiteDatabase.ReleaseAllIdle();
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().Equal("1=saved", "2=peer");
        }

        public enum TickOrder
        {
            /// <summary>Our tick after the other process's commit and before its Dispose.</summary>
            Before,
            /// <summary>Our tick inside the other process's Dispose, after its idle checkpoint.</summary>
            Inside,
            /// <summary>Our tick after the other process's Dispose returned (review H1).</summary>
            After
        }

        // P7, forced in each order (N4): process B writes and disposes while process A (this one) is
        // idle. The data file alone is complete when B's Dispose returns, and the WAL is empty once
        // both have detached. Inside and After need 3.2's "others all idle" branch: B checkpoints next
        // to the idle A instead of leaving everything in the WAL. B keeps its tenure until Dispose,
        // as on the phase 3 line, where an idle attached process is not tenure pressure. On this
        // line it is, so a B whose Dispose comes later than the 1 ms budget after its commit has no
        // tenure left, skips the step ("no-tenure"), and depends on A's tick instead (see the log).
        [OneFileTheory]
        [InlineData(TickOrder.Before)]
        [InlineData(TickOrder.Inside)]
        [InlineData(TickOrder.After)]
        public void Writer_that_leaves_next_to_an_idle_process_completes_the_data_file(TickOrder order)
        {
            Seed();
            var events = Listen();
            var table = IdleTable();
            var peer = StartPeer(Lingering);
            peer.Do("keep-tenure");
            string closed;
            using (var hold = new SharedLingerTickHold(table))
            {
                peer.Do("open");
                peer.Do("write:2");
                if (order == TickOrder.Before)
                {
                    hold.Release();
                    SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
                    hold.QueuedAt.Should().Be(1);
                    closed = peer.Do("close");
                }
                else if (order == TickOrder.Inside)
                {
                    peer.Do("hold:idle:checkpointed");
                    peer.Send("close");
                    peer.Reply("at:checkpointed");
                    DataFileAlone().Should().Equal(new[] { "1=saved", "2=peer" }, "B's idle checkpoint backfilled and synced next to the idle A");
                    LogEmpty.Should().BeFalse("nothing truncates while A is attached");
                    hold.Release();
                    SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
                    hold.QueuedAt.Should().Be(1);
                    peer.Send("go");
                    closed = peer.Reply("closed:");
                }
                else
                {
                    closed = peer.Do("close");
                    table.Idle.Should().BeTrue("A has not ticked yet");
                    DataFileAlone().Should().Equal(new[] { "1=saved", "2=peer" }, "B's Dispose returned");
                    hold.Release();
                    SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
                    hold.QueuedAt.Should().Be(1);
                }
            }
            peer.Seen("idle").Should().Equal(new[] { "due", "entered", "checkpointed" },
                "B checkpoints alone (Before) or next to an A that is only idle (Inside, After)");
            if (order == TickOrder.After) closed.Should().NotBe("closed:0", "A was still attached when B left");
            else closed.Should().Be("closed:0", "A had detached before B's final close");
            DataFileAlone().Should().Equal("1=saved", "2=peer");
            LogEmpty.Should().BeTrue("the last process to detach emptied the WAL");
            // A reports nothing: the commits were B's, and A's drain finished them or found them done.
            events.Skips(Filename).Should().BeEmpty();
            events.For(Filename).Should().BeEmpty();
            peer.Exit();
            using var cold = new LiteDatabase(Connection(0));
            Docs(cold).Should().Equal("1=saved", "2=peer");
        }

        // C4, asserted from S3b: two processes alternating read requests with writable connection
        // strings. A cold writable attach moves the writer epoch and fence, never the content words,
        // so the ticker that now compares the content words evicts nobody after the first round.
        [OneFileFact]
        public void Alternating_read_requests_of_two_processes_evict_nobody_after_the_first_round()
        {
            Seed();
            var peer = StartPeer(Lingering);
            var ours = new List<SharedMemoryReaderTable>();
            var theirs = new List<string>();
            var evaluations = new Dictionary<SharedMemoryReaderTable, int>();
            SharedIdleTicker.TickerStage = (stage, table) =>
            {
                if (stage != "evaluate" || table == null) return;
                lock (evaluations) evaluations[table] = evaluations.TryGetValue(table, out var count) ? count + 1 : 1;
            };
            int Evaluated(SharedMemoryReaderTable table) { lock (evaluations) return evaluations.TryGetValue(table, out var count) ? count : 0; }
            for (var round = 0; round < 5; round++)
            {
                using (var db = new LiteDatabase(Connection(Lingering)))
                {
                    Docs(db).Should().Equal("1=saved");
                    ours.Add(Engine(db).MappedReaderTable);
                }
                var table = ours[round];
                table.Idle.Should().BeTrue();
                peer.Do("open");
                peer.Do("read").Should().Be("read:1");
                theirs.Add(peer.Do("participant", "participant:"));
                peer.Do("close").Should().Be("closed:0");
                // Our ticker evaluated our idle participant after the other process's request.
                var seen = Evaluated(table);
                SpinWait.SpinUntil(() => Evaluated(table) >= seen + 2, TimeSpan.FromSeconds(10)).Should().BeTrue();
                table.Idle.Should().BeTrue("round {0}: a read request elsewhere moves no content word", round);
            }
            SharedIdleTicker.TickerStage = null;
            ours.Skip(1).All(table => ReferenceEquals(table, ours[1])).Should().BeTrue("our participant is reused after the first round");
            theirs.Skip(1).Should().AllBe(theirs[1], "the other process's participant is reused after the first round");
            peer.Seen("ticker").Should().BeEmpty("the other process queued no drain either");
            peer.Exit();
        }
    }
}
#endif
