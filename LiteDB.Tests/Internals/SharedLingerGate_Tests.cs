#if NET8_0_OR_GREATER
using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Direct;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Review L-1: an idle participant can also be released from inside native admission, where
    /// a Direct open holds the process-wide Direct gate. That drain waits for no other process.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerGate_Tests : SharedLingerDutyFixture
    {
        // Review round 2, D-3: a Dispose called from inside one of the connection's own calls is
        // deferred to the end of that call. It never waits itself; the call waits, before it
        // returns, for a tenure of the connection that is still releasing.
        [OneFileFact]
        public void Dispose_from_inside_a_call_does_not_wait_and_the_call_waits_for_the_releasing_tenure()
        {
            SharedEngine writerEngine = null;
            var dispose = false;
            using var disposedInside = new ManualResetEventSlim();
            Func<string, BsonValue, BsonValue> transform = (collection, value) =>
            {
                if (dispose)
                {
                    dispose = false;
                    writerEngine.Dispose();
                    disposedInside.Set();
                }
                return value;
            };
            LiteDB.Engine.EngineSettings Settings() => new LiteDB.Engine.EngineSettings
            { Filename = Filename, SharedOneFile = true, SharedLinger = Lingering, ReadTransform = transform };
            var readerEngine = new SharedEngine(Settings());
            var reader = new LiteDatabase(readerEngine, disposeOnClose: false);
            writerEngine = new SharedEngine(Settings());
            var writer = new LiteDatabase(writerEngine, disposeOnClose: false);
            var table = writerEngine.MappedReaderTable;
            writer.GetCollection("docs").Insert(Row(1));
            using var releasing = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            SharedMutexPin.TenureReleaseStage = () =>
            {
                if (releasing.IsSet) return;
                releasing.Set();
                resume.Wait(TimeSpan.FromSeconds(20));
            };
            try
            {
                // The sibling's read ends the writer connection's tenure; its holder stops before it drops its reference.
                Docs(reader).Should().Equal("1=saved");
                releasing.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                writerEngine.Pin.Should().BeNull();
                dispose = true;
                var call = new Thread(() =>
                {
                    try { Docs(writer); }
                    catch (Exception) { /* The outer read's fate is the one it has without linger. */ }
                });
                call.Start();
                disposedInside.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("a Dispose from inside a call never waits for a tenure");
                var returned = call.Join(TimeSpan.FromMilliseconds(300));
                resume.Set();
                call.Join(TimeSpan.FromSeconds(20)).Should().BeTrue();
                returned.Should().BeFalse("the call that carries the deferred Dispose waits for the connection's releasing tenure");
            }
            finally
            {
                resume.Set();
                SharedMutexPin.TenureReleaseStage = null;
            }
            // So the last connection's Dispose is the last reference again: when it returns the
            // participant has closed, or lingers clean after that connection's idle checkpoint.
            readerEngine.Dispose();
            (table.Closed || table.Idle).Should().BeTrue();
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().Equal("1=saved");
        }

        // Review round 2: the wait for a releasing tenure has the bound Dispose already gives calls
        // of other threads. At the bound Dispose reports, does not throw, and returns.
        // On phase 5 the wait is Dispose's own pin-release wait (SharedEngine.PinRelease): its one
        // bound is DisposeCallWait, and at the bound it raises DisposeCloseOverdue (event 3), not a
        // linger skip reason.
        [OneFileFact]
        public void Dispose_stops_waiting_for_a_releasing_tenure_at_its_bound_and_reports()
        {
            var events = Listen();
            var reader = new LiteDatabase(Connection(Lingering));
            var writer = new LiteDatabase(Connection(Lingering));
            var table = Engine(writer).MappedReaderTable;
            writer.GetCollection("docs").Insert(Row(1));
            using var releasing = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            SharedMutexPin.TenureReleaseStage = () =>
            {
                if (releasing.IsSet) return;
                releasing.Set();
                resume.Wait(SharedEngine.DisposeCallWait + TimeSpan.FromSeconds(30));
            };
            try
            {
                Docs(reader).Should().Equal("1=saved");
                releasing.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                reader.Dispose();
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                Exception thrown = null;
                var disposing = new Thread(() =>
                {
                    try { writer.Dispose(); }
                    catch (Exception error) { thrown = error; }
                });
                disposing.Start();
                disposing.Join(SharedEngine.DisposeCallWait + TimeSpan.FromSeconds(10)).Should().BeTrue("the wait is bounded: the holder is still held");
                elapsed.Stop();
                thrown.Should().BeNull("Dispose never throws because of this wait");
                elapsed.Elapsed.Should().BeGreaterThanOrEqualTo(SharedEngine.DisposeCallWait - TimeSpan.FromMilliseconds(50));
                events.Overdue(Filename).Should().Be(1);
                events.Skips(Filename).Should().BeEmpty("the overdue close is reported once, by DisposeCloseOverdue");
                // The holder still has its reference: the participant is attached. Its idle step took the
                // tenure again (main was already free) and completed the file meanwhile.
                table.Closed.Should().BeFalse();
                table.Idle.Should().BeFalse();
                LogEmpty.Should().BeTrue();
            }
            finally
            {
                resume.Set();
                SharedMutexPin.TenureReleaseStage = null;
            }
            // The last reference is released on the holder thread when it gets there; the file is already
            // complete, so the participant closes or, clean, lingers.
            SpinWait.SpinUntil(() => table.Closed || table.Idle, TimeSpan.FromSeconds(10)).Should().BeTrue();
            LogEmpty.Should().BeTrue();
            using (var next = new LiteDatabase(Connection(Lingering))) Docs(next).Should().Equal("1=saved");
        }

        [OneFileFact]
        public void Drain_under_the_direct_gate_never_sweeps_and_blocks_no_other_database()
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var other = System.IO.Path.Combine(_directory, "other.db");
            using (var seed = new LiteDatabase(other)) seed.GetCollection("docs").Insert(Row(5, "other"));
            SharedMemoryReaderTable table;
            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                table = Engine(db).MappedReaderTable;
                Docs(db).Should().Equal("1=saved");
            }
            table.Idle.Should().BeTrue();
            // From S3b the moved content words alone would start the drain at the next tick, on the
            // worker; hold the tick so the drain under test is the one started under the gate.
            using var tick = new SharedLingerTickHold(table);
            // Another process commits and stays: the drain is coordinated, not alone, and the WAL
            // has content, so a sweep would run and could wait for that process's bootstrap mutex.
            var peer = StartPeer(0);
            peer.Do("open");
            peer.Do("write:2");
            using var atSweep = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            SharedLogSweep.SweepStage = stage =>
            {
                if (stage != "detached") return;
                atSweep.Set();
                resume.Wait(TimeSpan.FromSeconds(20));
            };
            var gate = typeof(DirectProcessHost).GetField("Gate", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            // Exactly what NativeAdmission.Open does while DirectProcessHost.Attach holds its gate.
            var underGate = new Thread(() =>
            {
                lock (gate) SharedParticipantRegistry.ReleaseIdle(Filename, waitForClose: false, waitForIdleClose: false);
            });
            underGate.Start();
            try
            {
                SpinWait.SpinUntil(() => atSweep.IsSet || !underGate.IsAlive, TimeSpan.FromSeconds(20)).Should().BeTrue();
                var unrelated = Task.Run(() =>
                {
                    using var db = new LiteDatabase(other);
                    return Docs(db);
                });
                unrelated.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue(
                    "a drain under the process-wide Direct gate waits for no other process, so another database opens at once");
                unrelated.Result.Should().Equal("5=other");
                atSweep.IsSet.Should().BeFalse("the sweep can wait 2 s for another process's bootstrap mutex and never runs under that gate");
            }
            finally
            {
                resume.Set();
                underGate.Join();
                SharedLogSweep.SweepStage = null;
            }
            table.Closed.Should().BeTrue();
            // Nothing is stranded: the process that is still attached finishes the WAL when it leaves.
            peer.Do("close").Should().Be("closed:0");
            peer.Exit();
            DataFileAlone().Should().Equal("1=saved", "2=peer");
        }
    }
}
#endif
