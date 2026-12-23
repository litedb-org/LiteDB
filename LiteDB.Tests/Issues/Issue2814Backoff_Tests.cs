using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    public class Issue2814Backoff_Tests
    {
        private const int InitialDelayMilliseconds = 50;
        private const int MaxDelayMilliseconds = 1000;

        [Fact]
        public async Task Commits_under_a_long_lived_reader_do_not_each_wait_for_checkpoint_admission()
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(file.Filename);
            engine.Pragma(Pragmas.CHECKPOINT, 1);
            var clock = new FakeClock();
            var backoff = GetBackoff(engine);
            backoff.Timestamp = clock.Read;
            var before = backoff.WaitingAttempts;
            int Attempts() => backoff.WaitingAttempts - before;
            var id = 0;
            void Commit() => engine.Insert("rows", new[] { new BsonDocument { ["_id"] = ++id } }, BsonAutoId.Int32);

            using (var reader = HeldReader.Open(engine))
            {
                for (var i = 0; i < 50; i++) Commit();
                Attempts().Should().Be(1, "only the first commit may queue behind the held reader");

                clock.Advance(InitialDelayMilliseconds - 1);
                Commit();
                Attempts().Should().Be(1);
                clock.Advance(1);
                Commit();
                Commit();
                Attempts().Should().Be(2);

                // The delay doubled: another initial delay is not enough any more.
                clock.Advance(InitialDelayMilliseconds);
                Commit();
                Attempts().Should().Be(2);
                clock.Advance(InitialDelayMilliseconds);
                Commit();
                Attempts().Should().Be(3);

                // However long the reader lives, the delay never exceeds its cap.
                for (var i = 0; i < 10; i++)
                {
                    clock.Advance(MaxDelayMilliseconds);
                    Commit();
                }
                Attempts().Should().Be(13);
                await reader.CloseAsync();
            }

            // Still inside the back-off window: a commit that finds no open transaction checkpoints anyway.
            Commit();
            new FileInfo(LogFile(file)).Length.Should().Be(0);
            Attempts().Should().Be(13);

            // Success reset the back-off, so the next long reader is met with a waiting attempt at once.
            using (var reader = HeldReader.Open(engine))
            {
                Commit();
                Attempts().Should().Be(14);
                await reader.CloseAsync();
            }
        }

        [Fact]
        public async Task Closing_inside_the_back_off_window_still_checkpoints()
        {
            using var file = new TempFile();
            using (var engine = new LiteEngine(file.Filename))
            {
                engine.Pragma(Pragmas.CHECKPOINT, 1);
                var backoff = GetBackoff(engine);
                backoff.Timestamp = new FakeClock().Read;
                var before = backoff.WaitingAttempts;
                using (var reader = HeldReader.Open(engine))
                {
                    engine.Insert("rows", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
                    engine.Insert("rows", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32);
                    await reader.CloseAsync();
                }
                backoff.WaitingAttempts.Should().Be(before + 1);
                new FileInfo(LogFile(file)).Length.Should().BeGreaterThan(0);
            }
            File.Exists(LogFile(file)).Should().BeFalse("closing checkpoints without consulting the back-off");
        }

        [Fact]
        public async Task Waiting_attempts_outwait_a_reader_descheduled_inside_its_lease()
        {
            // A short reader preempted inside its lease stays for a whole time slice. Each one here
            // leaves 40 ms after the committer starts waiting for it: a fixed 10 ms wait never sees
            // it go, so the WAL grows without bound however often the back-off retries.
            const int OverstayMilliseconds = 40;
            using var file = new TempFile();
            using var engine = new LiteEngine(file.Filename);
            engine.Pragma(Pragmas.CHECKPOINT, 1);
            var clock = new FakeClock();
            GetBackoff(engine).Timestamp = clock.Read;
            var id = 0;
            void Commit() => engine.Insert("rows", new[] { new BsonDocument { ["_id"] = ++id, ["payload"] = new string('x', 4000) } }, BsonAutoId.Int32);

            // The gate retains the signal, so a reader thread scheduled late still leaves relative to
            // the start of the wait; it never waits for a transient waiter count to be visible.
            var gate = Gate(engine);
            var emptied = false;
            for (var attempt = 0; attempt < 8 && !emptied; attempt++)
            {
                using var waitBegun = new ManualResetEventSlim();
                gate.ExclusiveWaitBegun = waitBegun.Set;
                using var admitted = new ManualResetEventSlim();
                var reader = Task.Factory.StartNew(() =>
                {
                    engine.BeginTrans().Should().BeTrue();
                    try
                    {
                        admitted.Set();
                        waitBegun.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("every commit is due a waiting attempt");
                        Thread.Sleep(OverstayMilliseconds);
                    }
                    finally { engine.Rollback(); }
                }, TaskCreationOptions.LongRunning);
                admitted.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                // No delay exceeds MaxDelayMilliseconds, so this commit claims a waiting attempt.
                clock.Advance(MaxDelayMilliseconds);
                Commit();
                await reader;
                gate.ExclusiveWaitBegun = null;
                emptied = new FileInfo(LogFile(file)).Length == 0;
            }

            emptied.Should().BeTrue("a later waiting attempt must outwait the overstaying reader");
        }

        [Fact]
        public async Task Waiting_attempts_next_to_attached_processes_outwait_a_descheduled_reader()
        {
            // The same overstaying reader, on the checkpoint path of a one-file Shared writer whose
            // WAL may be emptied next to attached processes (TruncateWithPeers). The signals stand in
            // for that participant: no other process holds a reader lease, so only the local reader
            // keeps the WAL, and the ladder must outwait it there too (#3173).
            const int OverstayMilliseconds = 40;
            using var file = new TempFile();
            var signals = new AttachedPeersSignals();
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, CoordinationSignals = signals });
            engine.Pragma(Pragmas.CHECKPOINT, 1);
            var clock = new FakeClock();
            GetBackoff(engine).Timestamp = clock.Read;
            var id = 0;
            void Commit() => engine.Insert("rows", new[] { new BsonDocument { ["_id"] = ++id, ["payload"] = new string('x', 4000) } }, BsonAutoId.Int32);

            var gate = Gate(engine);
            var emptied = false;
            for (var attempt = 0; attempt < 8 && !emptied; attempt++)
            {
                using var waitBegun = new ManualResetEventSlim();
                gate.ExclusiveWaitBegun = waitBegun.Set;
                using var admitted = new ManualResetEventSlim();
                var reader = Task.Factory.StartNew(() =>
                {
                    engine.BeginTrans().Should().BeTrue();
                    try
                    {
                        admitted.Set();
                        waitBegun.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("every commit is due a waiting attempt");
                        Thread.Sleep(OverstayMilliseconds);
                    }
                    finally { engine.Rollback(); }
                }, TaskCreationOptions.LongRunning);
                admitted.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                clock.Advance(MaxDelayMilliseconds);
                Commit();
                await reader;
                gate.ExclusiveWaitBegun = null;
                emptied = new FileInfo(LogFile(file)).Length == 0;
            }

            signals.FencedScans.Should().BeGreaterThan(0, "the attempts took the path next to attached processes");
            emptied.Should().BeTrue("a later waiting attempt must outwait the overstaying reader next to attached processes");
        }

        /// <summary>A one-file participant with other processes attached and none of them reading.</summary>
        private sealed class AttachedPeersSignals : IWriteAdmissionSignals
        {
            private int _fencedScans;
            public int FencedScans => Volatile.Read(ref _fencedScans);
            public void ValidateWrite() { }
            public void FenceUncertain() { }
            public void Stopped(long tenure) { }
            public void BindState(EngineState state, long tenure) { }
            // Other processes are attached: the WAL is never emptied with every process excluded.
            public IDisposable TryEnterTruncate() => null;
            public int[] LocalReaders() => new int[0];
            public bool TruncateWithPeers => true;
            public IDisposable TryEnterReset() => new Lease();
            public int[] FencedReaders()
            {
                Interlocked.Increment(ref _fencedScans);
                return new int[0];
            }
            public void WalHeld(long walBytes, long checkpointBytes, int oldestVersion) { }
            public void StructuralBegin() { }
            public void StructuralEnd(int version) { }
            public void SlotReused() { }
            public void Committed(int version) { }
            private sealed class Lease : IDisposable { public void Dispose() { } }
        }

        private static TransactionGate Gate(LiteEngine engine)
        {
            var locker = typeof(LiteEngine).GetField("_locker", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(engine);
            return (TransactionGate)typeof(LockService).GetField("_transaction", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(locker);
        }

        private static string LogFile(TempFile file) => Path.ChangeExtension(file.Filename, null) + "-log.db";

        private static CheckpointBackoff GetBackoff(LiteEngine engine)
        {
            var walIndex = typeof(LiteEngine).GetField("_walIndex", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(engine);
            return (CheckpointBackoff)typeof(WalIndexService).GetField("_backoff", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(walIndex);
        }

        private sealed class FakeClock
        {
            private long _now = Stopwatch.Frequency;

            public long Read() => Interlocked.Read(ref _now);

            public void Advance(int milliseconds) => Interlocked.Add(ref _now, milliseconds * Stopwatch.Frequency / 1000);
        }

        private sealed class HeldReader : IDisposable
        {
            private readonly ManualResetEventSlim _release = new ManualResetEventSlim();
            private Task _task;

            public static HeldReader Open(LiteEngine engine)
            {
                var reader = new HeldReader();
                using var ready = new ManualResetEventSlim();
                reader._task = Task.Factory.StartNew(() =>
                {
                    engine.BeginTrans().Should().BeTrue();
                    try
                    {
                        ready.Set();
                        reader._release.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                    }
                    finally { engine.Rollback(); }
                }, TaskCreationOptions.LongRunning);
                ready.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                return reader;
            }

            public Task CloseAsync()
            {
                _release.Set();
                return _task;
            }

            public void Dispose()
            {
                _release.Set();
                _task.Wait(TimeSpan.FromSeconds(10));
                _release.Dispose();
            }
        }
    }
}
