#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    // Review finding 4 of #3146 (6 and 7 of #3132). The last writer kept the writer lock for as long as nobody asked,
    // and only its own holder thread could answer: a debugger break or a frozen container stopped all other processes.
    [Collection("SharedOneFilePublication")]
    public class SharedWriterTenureIdle_Tests
    {
        private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

        [OneFileTheory]
        [InlineData(false)] [InlineData(true)]
        public void An_idle_tenure_ends_without_being_asked_and_the_next_write_starts_one(bool explicitTransaction)
        {
            using var files = new SharedOneFilePublicationFixture();
            using (var engine = new SharedEngine(files.Settings))
            {
                for (var value = 1; value <= 3; value++)
                {
                    if (explicitTransaction) engine.BeginTrans().Should().BeTrue();
                    engine.Update("docs", new[] { Row(1, value) }).Should().Be(1);
                    var pin = engine.Pin;
                    if (explicitTransaction)
                    {
                        // A transaction is not idle, however long nothing is called.
                        Thread.Sleep(SharedMutexPin.IdleLimit + SharedMutexPin.IdleLimit);
                        engine.Pin.Should().BeSameAs(pin);
                        engine.Commit().Should().BeTrue();
                    }
                    // Null when it ended before this line looked.
                    pin?.WaitEnded(Generous).Should().BeTrue("nobody asks for the writer here");
                    engine.Pin.Should().BeNull();
                    Core(engine).Should().BeNull();
                    engine.MappedReaderTable.Authority.Map.Load(SharedMemoryLayout.WriterOwner).Should().Be(0);
                    files.WriteIsFree();
                }
            }
            using var cold = new LiteDatabase(files.Filename);
            Verify(cold, 3);
        }

        [OneFileFact]
        public async Task A_process_that_is_paused_while_idle_stops_nobody()
        {
            using var files = new SharedOneFilePublicationFixture();
            using (var engine = new SharedEngine(files.Settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                using var child = new MvccProcess("one-file-tenure", files.Filename, null);
                await child.Expect("ready");
                child.Send("write 1");
                await child.Expect("wrote 1");
                // Attached and quiet, this process asks for nothing: the child gives the writer back on its own.
                var map = engine.MappedReaderTable.Authority.Map;
                var clock = Stopwatch.StartNew();
                while (map.Load(SharedMemoryLayout.WriterOwner) != 0)
                {
                    clock.Elapsed.Should().BeLessThan(Generous);
                    Thread.Sleep(1);
                }
                // The owner is cleared a moment before the locks are free. A write that got them shows that the child let go.
                db.GetCollection("docs").Update(Row(1, 4)).Should().BeTrue();
                SharedProcessSignals.Stop(child.ProcessId);
                try
                {
                    var working = Task.Run(() =>
                    {
                        db.GetCollection("tenure").Count().Should().Be(1);
                        db.GetCollection("docs").Update(Row(1, 5)).Should().BeTrue();
                        using var other = new MvccProcess("one-file-tenure", files.Filename, null);
                        other.Expect("ready").GetAwaiter().GetResult();
                        other.Send("write 2");
                        other.Expect("wrote 2").GetAwaiter().GetResult();
                        other.Send("close");
                        other.Expect("done").GetAwaiter().GetResult();
                        other.Finish().GetAwaiter().GetResult();
                    });
                    (await Task.WhenAny(working, Task.Delay(Generous))).Should().BeSameAs(working, "the paused process holds nothing");
                    await working;
                }
                finally { SharedProcessSignals.Resume(child.ProcessId); }
                child.Send("write 3");
                await child.Expect("wrote 3");
                child.Send("close");
                await child.Expect("done");
                await child.Finish();
            }
            using var cold = new LiteDatabase(files.Filename);
            Verify(cold, 5);
            cold.GetCollection("tenure").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 2, 3);
        }

        // A tenure that ends next to an open snapshot leaves the log to a later checkpoint, as a requested end does.
        [OneFileFact]
        public void A_log_that_a_snapshot_held_at_the_idle_end_is_emptied_after_it()
        {
            using var fixture = new SharedOneFileTruncateFixture { PinIdleLimit = SharedMutexPin.IdleLimit };
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 4;
            var snapshot = fixture.Open().Query("docs", new Query());
            snapshot.Read().Should().BeTrue();
            for (var value = 1; value <= 12; value++) db.GetCollection("docs").Update(Row(1, value));
            engine.Pin?.WaitEnded(Generous).Should().BeTrue();
            fixture.LogLength.Should().BeGreaterThan(fixture.EmptyLength, "the snapshot reads through it");
            var rows = 1;
            while (snapshot.Read()) rows++;
            rows.Should().Be(160);
            snapshot.Dispose();
            db.Checkpoint();
            // The end of the next tenure removes an empty log, which may already have happened.
            fixture.LogLength.Should().BeLessOrEqualTo(fixture.EmptyLength);
            Verify(db, 12);
        }

        // Reads from the cache made room for a "writer": the tenure that their own last write had left behind.
        [OneFileFact]
        public void Reads_do_not_wait_for_the_idle_tenure_of_their_own_process()
        {
            using var files = new SharedOneFilePublicationFixture();
            using var engine = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle };
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            engine.Update("docs", new[] { Row(1, 0) });
            SharedOneFileWarmReads_Tests.Warm(engine, db);
            var yields = 0;
            engine.CoordinationStage = stage => { if (stage == "writer-pressure") yields++; };
            try
            {
                var hits = engine.CoordinatedReadHits;
                var reads = engine.MappedReaderTable.Reads;
                var map = engine.MappedReaderTable.Authority.Map;
                map.Load(SharedMemoryLayout.WriterOwner).Should().NotBe(0, "the tenure is there, and idle");
                for (var n = 0; n < 50; n++) db.GetCollection("docs").FindById(1)["value"].AsInt32.Should().Be(0);
                engine.CoordinatedReadHits.Should().BeGreaterThan(hits);
                yields.Should().Be(0);
                // A writer that asks still slows them down.
                var request = reads.RequestWriterTurn(Environment.TickCount64);
                reads.ShouldYieldToWriter(Environment.TickCount64).Should().BeTrue();
                reads.EndWriterTurn(request);
                reads.ShouldYieldToWriter(Environment.TickCount64).Should().BeFalse();
            }
            finally { engine.CoordinationStage = null; }
        }

        // Four threads that read without a pause, in a process that also wrote: another process still writes, every time.
        [OneFileFact]
        public async Task Constant_reads_leave_the_writers_of_other_processes_their_turn()
        {
            using var files = new SharedOneFilePublicationFixture();
            using (var engine = new SharedEngine(files.Settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                using var child = new MvccProcess("one-file-tenure", files.Filename, null);
                await child.Expect("ready");
                engine.Update("docs", new[] { Row(1, 1) });
                using var stop = new CancellationTokenSource();
                var reads = 0;
                var readers = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        db.GetCollection("docs").FindById(1)["value"].AsInt32.Should().Be(1);
                        Interlocked.Increment(ref reads);
                    }
                }, TaskCreationOptions.LongRunning)).ToArray();
                try
                {
                    for (var id = 1; id <= 25; id++)
                    {
                        var before = Volatile.Read(ref reads);
                        child.Send("write " + id);
                        await child.Expect("wrote " + id);
                        SpinWait.SpinUntil(() => Volatile.Read(ref reads) > before || readers.Any(x => x.IsCompleted), Generous).Should().BeTrue();
                    }
                }
                finally { stop.Cancel(); await Task.WhenAll(readers); }
                child.Send("close");
                await child.Expect("done");
                await child.Finish();
            }
            using var cold = new LiteDatabase(files.Filename);
            Verify(cold, 1);
            cold.GetCollection("tenure").Count().Should().Be(25);
        }
    }
}
#endif
