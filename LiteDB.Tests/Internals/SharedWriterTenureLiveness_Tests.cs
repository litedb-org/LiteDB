#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;
using Xunit.Abstractions;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    // When a tenure ends for somebody who asked: the budget runs from a ready core, a boundary
    // end reaches the holder at once, and neither a lost wake nor a waiter without a request
    // record can outlast the holder's bounded wait. Each test runs on the platform's own wait
    // primitive (Linux futex, Windows named event, macOS named semaphore).
    [Collection("SharedOneFilePublication")]
    public class SharedWriterTenureLiveness_Tests
    {
        private static readonly TimeSpan Generous = TimeSpan.FromSeconds(5);
        private const int LongWait = 60_000;
        private readonly ITestOutputHelper _output;
        public SharedWriterTenureLiveness_Tests(ITestOutputHelper output) => _output = output;

        [OneFileFact]
        public void Budget_runs_from_a_ready_core_not_from_the_first_look_at_pressure()
        {
            using var files = new SharedOneFilePublicationFixture();
            using var engine = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle };
            var authority = engine.MappedReaderTable.Authority;
            var count = new SharedWriterTenure(authority, transactionBudget: 3, millisecondBudget: int.MaxValue);
            var time = new SharedWriterTenure(authority, transactionBudget: int.MaxValue, millisecondBudget: 250);
            var unobserved = new SharedWriterTenure(authority, transactionBudget: int.MaxValue, millisecondBudget: 250);
            using (authority.Requests.Enter())
            {
                // The holder looks at pressure as soon as it owns main; the owner is still opening.
                count.ShouldEnd().Should().BeFalse();
                time.ShouldEnd().Should().BeFalse();
                unobserved.ShouldEnd().Should().BeFalse();
                Thread.Sleep(400);
                time.ShouldEnd().Should().BeFalse("an open longer than the budget spends none of it");
                count.Ready(); time.Ready(); unobserved.Ready();
                time.ShouldEnd(boundary: true).Should().BeFalse("the clock started at ready");
                count.ShouldEnd(boundary: true).Should().BeFalse();
                count.ShouldEnd(boundary: true).Should().BeFalse();
                count.ShouldEnd(boundary: true).Should().BeTrue("three completed operations after ready");
                Thread.Sleep(400);
                time.ShouldEnd().Should().BeTrue("the budget elapsed after ready");
                // Pressure seen before ready starts the clock at ready itself, not at the next look.
                unobserved.ShouldEnd().Should().BeTrue("nobody looked since ready, yet the budget ran");
            }
            count.ShouldEnd().Should().BeFalse();
            time.ShouldEnd().Should().BeFalse();
        }

        [OneFileFact]
        public void Pressured_tenure_completes_its_operation_budget_after_a_slow_open()
        {
            using var files = new SharedOneFilePublicationFixture();
            using var engine = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle };
            var authority = engine.MappedReaderTable.Authority;
            using var waiting = HolderWaits(authority, LongWait);
            using (authority.Requests.Enter())
            using (var held = new TestPin(new SharedWriterTenure(authority, transactionBudget: 3, millisecondBudget: LongWait)))
            {
                // The request predates the tenure, and the holder has seen it before the core is ready.
                waiting.Wait(Generous).Should().BeTrue();
                Thread.Sleep(50);
                held.Pin.MarkReady(TimeSpan.Zero);
                held.Pin.Exit(hold: false);
                held.Pin.TryEnter().Should().BeTrue("one completed operation of three");
                held.Pin.Exit(hold: false);
                held.Pin.TryEnter().Should().BeTrue("two completed operations of three");
                held.Pin.Exit(hold: false);
                held.Pin.TryEnter().Should().BeFalse("the third completed operation ended the tenure");
                held.Released(Generous).Should().BeTrue();
                held.Closed.Should().Be(1);
            }
            authority.Map.WaitObserved = null;
        }

        [OneFileFact]
        public void Boundary_end_wakes_the_holder_instead_of_waiting_for_its_timer()
        {
            using var files = new SharedOneFilePublicationFixture();
            using var engine = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle };
            var authority = engine.MappedReaderTable.Authority;
            using var waiting = HolderWaits(authority, LongWait);
            using (authority.Requests.Enter())
            using (var held = new TestPin(new SharedWriterTenure(authority, transactionBudget: 1, millisecondBudget: LongWait)))
            {
                held.Pin.MarkReady(TimeSpan.Zero);
                // The holder sleeps for a minute on the platform's wait primitive.
                waiting.Wait(Generous).Should().BeTrue();
                var clock = Stopwatch.StartNew();
                held.Pin.Exit(hold: false);
                held.Released(Generous).Should().BeTrue("the operation that ended its tenure woke the holder");
                _output.WriteLine("released after " + clock.Elapsed.TotalMilliseconds + " ms");
                held.Closed.Should().Be(1);
            }
            authority.Map.WaitObserved = null;
        }

        [OneFileFact]
        public void Boundary_end_wakes_the_holder_for_a_remote_requester()
        {
            using var files = new SharedOneFilePublicationFixture();
            using var engine = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle };
            var authority = engine.MappedReaderTable.Authority;
            var map = authority.Map;
            var slot = Enumerable.Range(0, authority.Header.Processes)
                .First(candidate => candidate != authority.Slot && map.Load(SharedMemoryLayout.Blocks + (long)candidate * authority.Header.Stride) == 0);
            var block = SharedMemoryLayout.Blocks + (long)slot * authority.Header.Stride;
            using var stop = new ManualResetEventSlim();
            // Another process's record, renewed without any wake: no local caller is queued here.
            map.Write(block + 16, Guid.NewGuid().ToByteArray());
            map.Store(block, 1);
            map.Store(block + SharedMemoryLayout.RequestExpiry, Environment.TickCount64 + SharedWriterRequests.ExpiryMilliseconds);
            map.Store(block + SharedMemoryLayout.TenureRequest, map.Increment(SharedMemoryLayout.RequestSequence));
            var renewal = new Thread(() =>
            {
                do map.Store(block + SharedMemoryLayout.RequestExpiry, Environment.TickCount64 + SharedWriterRequests.ExpiryMilliseconds);
                while (!stop.Wait(20));
            }) { IsBackground = true };
            renewal.Start();
            try
            {
                using var waiting = HolderWaits(authority, LongWait);
                using (var held = new TestPin(new SharedWriterTenure(authority, transactionBudget: 1, millisecondBudget: LongWait)))
                {
                    held.Pin.MarkReady(TimeSpan.Zero);
                    // Pressured by the remote record, the holder sleeps for a minute.
                    waiting.Wait(Generous).Should().BeTrue();
                    authority.Requests.Pending.Should().BeFalse("the request is remote");
                    held.Pin.Exit(hold: false);
                    held.Released(Generous).Should().BeTrue("the operation that ended its tenure woke the holder");
                    held.Closed.Should().Be(1);
                }
            }
            finally
            {
                stop.Set();
                renewal.Join(Generous);
                map.Zero(block, authority.Header.Stride);
                authority.Map.WaitObserved = null;
            }
        }

        [OneFileFact]
        public void Request_published_without_a_wake_is_seen_within_one_idle_wait()
        {
            using var files = new SharedOneFilePublicationFixture();
            using (var holder = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle })
            using (var peer = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle })
            {
                holder.Update("docs", new[] { Row(1, 1) }).Should().Be(1);
                var pin = holder.Pin;
                var authority = holder.MappedReaderTable.Authority;
                var map = authority.Map;
                using var idle = HolderWaits(authority, SharedWriterTenure.IdleWaitMilliseconds);
                idle.Wait(Generous).Should().BeTrue("an alone holder sleeps without pressure");
                int dropped = 0, idleWaits = 0, published = 0;
                map.SimulateLostWake = () => { Interlocked.Increment(ref dropped); return true; };
                map.WaitObserved = (stage, value) =>
                {
                    if (stage == "rechecked" && value == SharedWriterTenure.IdleWaitMilliseconds &&
                        Volatile.Read(ref published) != 0) Interlocked.Increment(ref idleWaits);
                };
                try
                {
                    var clock = Stopwatch.StartNew();
                    SharedWriterRequests.RequestStage = stage =>
                    {
                        if (stage == "request-published") Volatile.Write(ref published, 1);
                    };
                    // A record and nobody at the turnstile: only the holder's bounded wait can find it.
                    using (authority.Requests.Enter())
                    {
                        SharedWriterRequests.RequestStage = null;
                        Task.Run(pin.WaitReleased).Wait(Generous).Should().BeTrue("the tenure ended without any wake");
                        _output.WriteLine("handed off " + clock.Elapsed.TotalMilliseconds + " ms after a dropped wake");
                    }
                    Volatile.Read(ref dropped).Should().BeGreaterThan(0, "the publication's wake was dropped");
                    Volatile.Read(ref idleWaits).Should().BeLessThanOrEqualTo(1,
                        "no un-pressured wait begins once the record exists; one may already have been decided");
                    Core(holder).Should().BeNull();
                    files.WriteIsFree();

                    // Every wake stays lost: real waiters in both directions still proceed.
                    Exception failure = null;
                    var writer = new Thread(() => failure = Record.Exception(() =>
                        peer.Update("docs", new[] { Row(2, 7) }).Should().Be(1))) { IsBackground = true };
                    writer.Start();
                    writer.Join(Generous).Should().BeTrue("a sibling's request is found by the bounded wait");
                    failure.Should().BeNull();
                    holder.Update("docs", new[] { Row(1, 2) }).Should().Be(1);
                }
                finally { SharedWriterRequests.RequestStage = null; map.SimulateLostWake = null; map.WaitObserved = null; }
            }
            using var cold = new LiteDatabase(files.Filename);
            cold.GetCollection("docs").FindById(1)["value"].AsInt32.Should().Be(2);
            cold.GetCollection("docs").FindById(2)["value"].AsInt32.Should().Be(7);
            cold.GetCollection("docs").Count().Should().Be(160);
        }

        [OneFileFact]
        public void Waiter_without_a_request_record_is_seen_at_the_turnstile()
        {
            using var files = new SharedOneFilePublicationFixture();
            using (var holder = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle })
            {
                holder.Update("docs", new[] { Row(1, 1) }).Should().Be(1);
                var pin = holder.Pin;
                var authority = holder.MappedReaderTable.Authority;
                var name = SharedMutexNameFactory.Create(files.Filename, files.Settings.SharedMutexNameStrategy);
                using var queued = new ManualResetEventSlim();
                using var acquired = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                var idleWaits = 0;
                authority.Map.WaitObserved = (stage, value) =>
                {
                    if (stage == "rechecked" && value == SharedWriterTenure.IdleWaitMilliseconds && queued.IsSet)
                        Interlocked.Increment(ref idleWaits);
                };
                Exception failure = null;
                // A waiter whose request record lapsed (its renewal did not run): only the turnstile shows it.
                var waiter = new Thread(() => failure = Record.Exception(() =>
                {
                    using var main = SharedMutexFactory.Create(name);
                    using var turn = SharedMutexFactory.Create(name + ".Turn");
                    var turnstile = new SharedMutexTurnstile(turn) { BeforeMainWait = queued.Set };
                    try { turnstile.Wait(main); } catch (AbandonedMutexException) { }
                    try { acquired.Set(); release.Wait(Generous); }
                    finally { main.ReleaseMutex(); }
                })) { IsBackground = true };
                var clock = Stopwatch.StartNew();
                waiter.Start();
                try
                {
                    acquired.Wait(Generous).Should().BeTrue("the holder found the silent waiter and ended its idle tenure");
                    _output.WriteLine("silent waiter served after " + clock.Elapsed.TotalMilliseconds + " ms");
                    authority.Map.Load(authority.Block + SharedMemoryLayout.TenureRequest).Should().Be(0, "no request was involved");
                    pin.WaitReleased();
                    Core(holder).Should().BeNull();
                    files.WriteIsFree();
                    // One probe per idle wait; a wait that returns a tick early defers it once.
                    Volatile.Read(ref idleWaits).Should().BeLessThanOrEqualTo(3);
                }
                finally { release.Set(); authority.Map.WaitObserved = null; }
                waiter.Join(Generous).Should().BeTrue();
                failure.Should().BeNull();
                holder.Update("docs", new[] { Row(1, 2) }).Should().Be(1);
            }
            using var cold = new LiteDatabase(files.Filename);
            Verify(cold, 2);
        }

        [OneFileFact]
        public void Attaching_participant_without_a_live_request_is_pressure_only_while_it_waits()
        {
            using var files = new SharedOneFilePublicationFixture();
            using (var holder = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle })
            {
                holder.Update("docs", new[] { Row(1, 1) }).Should().Be(1);
                var pin = holder.Pin;
                var authority = holder.MappedReaderTable.Authority;
                var map = authority.Map;
                long Block(int slot) => SharedMemoryLayout.Blocks + (long)slot * authority.Header.Stride;
                var slot = Enumerable.Range(0, authority.Header.Processes)
                    .First(candidate => candidate != authority.Slot && map.Load(Block(candidate)) == 0);
                var name = SharedMutexNameFactory.Create(files.Filename, files.Settings.SharedMutexNameStrategy);
                using var acquired = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                Exception failure = null;
                // What an attach does once its request record lapsed: it has claimed a slot
                // (incarnation first, Ready last) and waits for main at the turnstile, with the
                // attach's own time limit.
                var attacher = new Thread(() => failure = Record.Exception(() =>
                {
                    using var main = SharedMutexFactory.Create(name);
                    using var turn = SharedMutexFactory.Create(name + ".Turn");
                    try { new SharedMutexTurnstile(turn).TryWait(main, Generous).Should().BeTrue(); }
                    catch (AbandonedMutexException) { }
                    try { acquired.Set(); release.Wait(Generous); }
                    finally { main.ReleaseMutex(); }
                })) { IsBackground = true };
                var clock = Stopwatch.StartNew();
                try
                {
                    map.Write(Block(slot) + 16, Guid.NewGuid().ToByteArray());
                    map.Store(Block(slot), 1);
                    attacher.Start();
                    acquired.Wait(Generous).Should().BeTrue("the holder found the attacher at the turnstile");
                    _output.WriteLine("attacher served after " + clock.Elapsed.TotalMilliseconds + " ms");
                    map.Load(Block(slot) + SharedMemoryLayout.TenureRequest).Should().Be(0, "no request was involved");
                    map.Load(authority.Block + SharedMemoryLayout.TenureRequest).Should().Be(0);
                    pin.WaitReleased();
                    Core(holder).Should().BeNull();
                    files.WriteIsFree();
                    release.Set();
                    attacher.Join(Generous).Should().BeTrue();
                    failure.Should().BeNull();
                    // Attached, Ready and no longer waiting: the writer keeps its next tenure.
                    holder.Update("docs", new[] { Row(1, 2) }).Should().Be(1);
                    var next = holder.Pin;
                    Thread.Sleep(SharedWriterTenure.IdleWaitMilliseconds * 5);
                    holder.Pin.Should().BeSameAs(next);
                    map.Load(Block(slot)).Should().Be(1);
                }
                finally { release.Set(); map.Zero(Block(slot), authority.Header.Stride); }
            }
            using var cold = new LiteDatabase(files.Filename);
            Verify(cold, 2);
        }

        [OneFileFact]
        public void Owner_idle_for_the_whole_time_budget_hands_off_at_once()
        {
            using var files = new SharedOneFilePublicationFixture();
            using var engine = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle };
            var authority = engine.MappedReaderTable.Authority;
            var tenure = new SharedWriterTenure(authority, transactionBudget: int.MaxValue, millisecondBudget: int.MaxValue);
            var budget = TimeSpan.FromMilliseconds(int.MaxValue);
            tenure.ShouldEnd(idle: budget).Should().BeFalse("idleness alone is not pressure");
            using (authority.Requests.Enter())
            {
                tenure.ShouldEnd(idle: budget).Should().BeFalse("no budget runs before the core is ready");
                tenure.Ready();
                tenure.ShouldEnd(boundary: true).Should().BeFalse("an owner that just operated keeps its budget");
                tenure.ShouldEnd(idle: budget - TimeSpan.FromMilliseconds(1)).Should().BeFalse();
                tenure.ShouldEnd(idle: budget).Should().BeTrue("the owner left the whole budget unused");
            }

            // Through a real pin: the owner's next operation finds the idle tenure ended.
            using var waiting = HolderWaits(authority, SharedWriterTenure.IdleWaitMilliseconds);
            using (var held = new TestPin(new SharedWriterTenure(authority, transactionBudget: int.MaxValue, millisecondBudget: 200)))
            {
                held.Pin.MarkReady(TimeSpan.Zero);
                held.Pin.Exit(hold: false);
                waiting.Wait(Generous).Should().BeTrue();
                Thread.Sleep(400);
                using (authority.Requests.Enter())
                {
                    // The request is younger than the 200 ms budget; the owner has been idle longer.
                    held.Pin.TryEnter().Should().BeFalse("an idle owner hands off as soon as somebody asks");
                    held.Released(Generous).Should().BeTrue();
                }
                held.Closed.Should().Be(1);
            }
            authority.Map.WaitObserved = null;
        }

        // Set once a holder of this authority is about to sleep with the given timeout.
        private static ManualResetEventSlim HolderWaits(SharedMemoryAuthority authority, int milliseconds)
        {
            var waiting = new ManualResetEventSlim();
            authority.Map.WaitObserved = (stage, value) =>
            {
                if (stage == "rechecked" && value == milliseconds) waiting.Set();
            };
            return waiting;
        }

        // A real pin and holder thread on private mutexes, with a tenure whose budgets the test chooses.
        private sealed class TestPin : IDisposable
        {
            private readonly Mutex _main, _turn;
            private int _closed;
            internal SharedMutexPin Pin { get; }
            internal int Closed => Volatile.Read(ref _closed);

            internal TestPin(SharedWriterTenure tenure)
            {
                var name = "LiteDB.Tests.TenurePin." + Guid.NewGuid().ToString("N");
                _main = SharedMutexFactory.Create(name);
                _turn = SharedMutexFactory.Create(name + ".Turn");
                Pin = SharedMutexPin.AcquireTenure(_main, new SharedMutexTurnstile(_turn), () => false,
                    (pin, abandoned) => Interlocked.Increment(ref _closed), tenure, LongIdle);
            }

            internal bool Released(TimeSpan timeout) => Task.Run(Pin.WaitReleased).Wait(timeout);

            public void Dispose()
            {
                Pin.RequestRelease(force: true);
                Released(Generous);
                _main.Dispose(); _turn.Dispose();
            }
        }
    }
}
#endif
