#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Shared linger slice S4, the idle side (design v2.3 sections 3.3, 5.3, 7.1, 7.2): an idle
    /// participant leaves at the first tick after the exclusive sequence moved, reads the sequence
    /// afresh at every idle entry, and a drain an exclusive request started never sweeps. The
    /// requester is simulated by incrementing the mapped word; the requester itself is tested in
    /// <see cref="SharedLingerExclusiveHandoff_Tests"/>.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerExclusiveSequence_Tests : SharedLingerDutyFixture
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

        private SharedMemoryReaderTable IdleTable(Action<SharedMemoryReaderTable> whileActive = null)
        {
            SharedMemoryReaderTable table;
            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                Docs(db).Should().Contain("1=saved");
                table = Engine(db).MappedReaderTable;
                whileActive?.Invoke(table);
            }
            table.Idle.Should().BeTrue();
            return table;
        }

        private static void Request(SharedMemoryReaderTable table) => table.Authority.Map.Increment(SharedMemoryLayout.ExclusiveSequence);

        /// <summary>At least <paramref name="count"/> evaluations of <paramref name="table"/> by the ticker, observed after now.</summary>
        private static void Evaluations(SharedMemoryReaderTable table, int count)
        {
            var seen = 0;
            using var enough = new ManualResetEventSlim();
            SharedIdleTicker.TickerStage = (stage, current) =>
            {
                if (stage == "evaluated" && Interlocked.Increment(ref seen) >= count) enough.Set();
            };
            try { enough.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue("the ticker keeps evaluating an idle participant"); }
            finally { SharedIdleTicker.TickerStage = null; }
        }

        // 5.3 and 7.2: a moved sequence is an exclusive requester waiting. The drain is storage-free
        // (nothing changed), queued at the first tick after the request.
        [OneFileFact]
        public void Moved_exclusive_sequence_drains_the_idle_participant_at_the_next_tick()
        {
            Seed();
            var table = IdleTable();
            var final = new List<string>();
            using (var hold = new SharedLingerTickHold(table))
            {
                Request(table);
                table.Idle.Should().BeTrue("no tick has evaluated it since the request");
                SharedMemoryFinalClose.FinalCloseStage = stage => { lock (final) final.Add(stage); };
                hold.Release();
                SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue("an exclusive requester waits");
                hold.QueuedAt.Should().Be(1, "the first tick after the request drains it");
            }
            SharedMemoryFinalClose.FinalCloseStage = null;
            lock (final) final.Should().NotContain("write", "nothing changed: the drain opens no storage");
            using var reopened = new LiteDatabase(Connection(0));
            Docs(reopened).Should().Equal("1=saved");
        }

        // 3.3: the sequence is read afresh at every idle entry. A request answered (or abandoned)
        // while the participant was active must not end a later idle interval: once for the first
        // interval and again after the participant was reused.
        [OneFileFact]
        public void Exclusive_sequence_moved_while_active_does_not_end_the_next_idle_interval()
        {
            Seed();
            var table = IdleTable(whileActive: Request);
            Evaluations(table, 3);
            table.Idle.Should().BeTrue("the request came before this interval began");
            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                Engine(db).MappedReaderTable.Should().BeSameAs(table, "the idle participant is reused");
                table.Idle.Should().BeFalse();
                Request(table);
                Docs(db).Should().Contain("1=saved");
            }
            table.Idle.Should().BeTrue();
            Evaluations(table, 3);
            table.Idle.Should().BeTrue("the second interval read the sequence afresh");
        }

        // 3.5 and 7.3: a drain started by an exclusive request never sweeps. Here another process
        // is attached, so the drain's final close is not alone; an expiry would sweep after it.
        [OneFileTheory]
        [InlineData(true)]
        [InlineData(false)]
        public void Drain_started_by_an_exclusive_request_never_sweeps(bool requested)
        {
            Seed();
            var table = IdleTable();
            var peer = StartPeer(0);
            peer.Do("open");
            var stages = SweepStages(() =>
            {
                if (requested) Request(table);
                else table.ReleaseIdle().Should().BeTrue();
                SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
            });
            if (requested) stages.Should().BeEmpty("the requester holds DMS or the bootstrap mutex and replays the WAL itself");
            else stages.Should().Contain("detached", "an ordinary drain that was not alone sweeps after it detached");
            peer.Do("read").Should().Be("read:1");
            peer.Exit();
        }
    }
}
#endif
