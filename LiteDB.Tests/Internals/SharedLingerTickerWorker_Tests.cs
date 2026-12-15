#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Shared linger slice S3a, review round 1: the drain worker's lanes when a drain hands its lane
    /// over with nothing queued behind it, and when a drain throws.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerTickerWorker_Tests : SharedLingerDutyFixture
    {
        private long _offset;

        public SharedLingerTickerWorker_Tests() => SharedIdleTicker.Clock = () => Environment.TickCount64 + Interlocked.Read(ref _offset);

        public override void Dispose()
        {
            SharedIdleTicker.TickerStage = null;
            base.Dispose();
            SharedIdleTicker.Clock = null;
        }

        private void Expire() => Interlocked.Add(ref _offset, 2L * Lingering);

        private string Other(string name) => Path.Combine(_directory, name);

        private static SharedMemoryReaderTable IdleTable(string filename)
        {
            SharedMemoryReaderTable table;
            using (var db = new LiteDatabase(new ConnectionString
            { Filename = filename, Connection = ConnectionType.Shared, SharedOneFile = true, SharedLinger = Lingering }))
            {
                db.GetCollection("docs").Count();
                table = Engine(db).MappedReaderTable;
            }
            table.Idle.Should().BeTrue();
            return table;
        }

        private static readonly (string, bool) QuickLane = (SharedIdleTicker.WorkerName + " (unchanged)", false);
        private static (string, bool) Current() => (Thread.CurrentThread.Name, Thread.CurrentThread.IsThreadPoolThread);

        // K3: the drain hands the unchanged lane over while nothing is queued behind it. A
        // participant that expires afterwards must get a thread of its own, not wait behind it.
        [OneFileFact]
        public void Lane_handed_over_while_empty_serves_a_drain_queued_later()
        {
            using (var seed = new LiteDatabase(Connection(Lingering))) seed.GetCollection("docs").Insert(Row(1));
            var moved = IdleTable(Filename);
            using var atDrain = new ManualResetEventSlim();
            using var leaveDrain = new ManualResetEventSlim();
            using var atStorage = new ManualResetEventSlim();
            using var leaveStorage = new ManualResetEventSlim();
            SharedIdleTicker.TickerStage = (stage, table) =>
            {
                if (stage != "drain" || !ReferenceEquals(table, moved) || atDrain.IsSet) return;
                atDrain.Set();
                leaveDrain.Wait(TimeSpan.FromSeconds(20));
            };
            SharedMemoryReaderTable late = null;
            (string, bool) lateOn = default;
            try
            {
                Expire();
                atDrain.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("queued unchanged, alone on its lane");
                var peer = StartPeer(0);
                peer.Do("open");
                peer.Do("write:2");
                peer.Do("close");
                peer.Exit();
                SharedMemoryFinalClose.FinalCloseStage = stage =>
                {
                    if (stage == "begin" && atStorage.IsSet) lateOn = Current();
                    if (stage != "opened" || atStorage.IsSet) return;
                    atStorage.Set();
                    leaveStorage.Wait(TimeSpan.FromSeconds(20));
                };
                leaveDrain.Set();
                atStorage.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the moved drain handed the empty lane over and opened storage");
                late = IdleTable(Other("late.db"));
                Expire();
                SpinWait.SpinUntil(() => late.Closed, TimeSpan.FromSeconds(3)).Should().BeTrue(
                    "a drain queued after the hand-over does not wait behind the checkpoint");
                moved.Closed.Should().BeFalse();
            }
            finally
            {
                leaveDrain.Set();
                leaveStorage.Set();
            }
            SpinWait.SpinUntil(() => moved.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
            SharedMemoryFinalClose.FinalCloseStage = null;
            lateOn.Should().Be(QuickLane);
            SpinWait.SpinUntil(() => !SharedIdleTicker.WorkerRunning, TimeSpan.FromSeconds(5)).Should().BeTrue("the former owner exits after its drain");
            LogEmpty.Should().BeTrue();
            using var db = new LiteDatabase(Filename);
            Docs(db).Should().Equal("1=saved", "2=peer");
        }

        // K4: an exception that escapes a drain (final close catches only I/O and LiteDB errors)
        // must not end the worker thread, which would end the process, nor leave the cap counting.
        [OneFileFact]
        public void Worker_survives_a_drain_that_throws_and_serves_the_next_one()
        {
            var failing = IdleTable(Other("failing.db"));
            var thrown = 0;
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                if (stage == "begin" && Interlocked.Exchange(ref thrown, 1) == 0) throw new InvalidOperationException("The drain fails.");
            };
            Expire();
            SpinWait.SpinUntil(() => failing.Closed, TimeSpan.FromSeconds(5)).Should().BeTrue("the failed drain still released the participant");
            thrown.Should().Be(1);
            SpinWait.SpinUntil(() => SharedIdleTicker.Draining == 0, TimeSpan.FromSeconds(5)).Should().BeTrue("a failed drain stops counting once released");
            (string, bool) nextOn = default;
            SharedMemoryFinalClose.FinalCloseStage = stage => { if (stage == "begin") nextOn = Current(); };
            var next = IdleTable(Other("next.db"));
            Expire();
            SpinWait.SpinUntil(() => next.Closed, TimeSpan.FromSeconds(5)).Should().BeTrue("the lane still drains");
            SharedMemoryFinalClose.FinalCloseStage = null;
            nextOn.Should().Be(QuickLane);
            using (var direct = new LiteDatabase(Other("failing.db"))) direct.GetCollection("docs").Count().Should().Be(0);
        }
    }
}
#endif
