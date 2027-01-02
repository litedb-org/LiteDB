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
    // A participant is pressure while it waits for main and never after. Its request record
    // makes it visible at once; while it waits it also holds the turnstile, which a starved or
    // stopped process cannot let go of and a dead one releases. A record that nobody renews
    // stops counting at its own expiry.
    [Collection("SharedOneFilePublication")]
    public class SharedWriterTenureAttach_Tests
    {
        private static readonly TimeSpan Generous = TimeSpan.FromSeconds(5);
        private const int Operations = 64;
        private readonly ITestOutputHelper _output;
        public SharedWriterTenureAttach_Tests(ITestOutputHelper output) => _output = output;

        [OneFileFact]
        public async Task Attacher_whose_request_lapsed_is_served_by_a_tenure_that_began_after_its_claim()
        {
            using var files = new SharedOneFilePublicationFixture();
            using (var holder = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle })
            using (var child = new MvccProcess("one-file-attach-lapsed", files.Filename, null))
            {
                var authority = holder.MappedReaderTable.Authority;
                await child.Expect("claimed");
                // The tenure begins after the attacher's claim and holds a transaction when the
                // request arrives, so the request alone cannot end it.
                holder.BeginTrans().Should().BeTrue();
                holder.Update("docs", new[] { Row(1, 1) }).Should().Be(1);
                var pin = holder.Pin;
                child.Send("go");
                // Synchronous waits from here: the explicit transaction belongs to this thread.
                child.Expect("stalled").GetAwaiter().GetResult();
                var block = Block(authority, SlotOf(authority, child.ProcessId));
                // Nothing renews the record now: it lapses while the attacher waits for main.
                SpinWait.SpinUntil(() => !authority.Requests.HasPressure(Environment.TickCount64), Generous)
                    .Should().BeTrue("the unrenewed record expires");
                authority.Map.Load(block + SharedMemoryLayout.TenureRequest).Should().BeGreaterThan(0, "the record is expired, not retired");
                holder.Commit().Should().BeTrue();
                var clock = Stopwatch.StartNew();
                var line = child.ReadLine(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
                _output.WriteLine(line + "; " + clock.ElapsedMilliseconds + " ms after the commit");
                line.Should().StartWith("attached", "an attacher with a lapsed record is still visible while it waits");
                pin.WaitReleased();

                // Attached and idle: it asks for nothing, so the next tenure keeps going.
                holder.Update("docs", new[] { Row(1, 2) }).Should().Be(1);
                KeepsOneTenure(holder, 3);
                child.Send("close"); await child.Expect("done"); await child.Finish();
            }
            using var cold = new LiteDatabase(files.Filename);
            Verify(cold, 2 + Operations);
        }

        [OneFileFact]
        public void Request_record_that_nobody_renews_stops_counting_at_its_expiry()
        {
            using var files = new SharedOneFilePublicationFixture();
            using (var holder = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle })
            {
                holder.Update("docs", new[] { Row(1, 1) }).Should().Be(1);
                var authority = holder.MappedReaderTable.Authority;
                var map = authority.Map;
                var slot = Enumerable.Range(0, authority.Header.Processes)
                    .First(candidate => candidate != authority.Slot && map.Load(Block(authority, candidate)) == 0);
                var block = Block(authority, slot);
                try
                {
                    // A requester that stopped renewing (dead, stopped or starved): Ready, a ticket,
                    // and the expiry it wrote at its last renewal.
                    map.Write(block + 16, Guid.NewGuid().ToByteArray());
                    map.Store(block, 1);
                    var ticket = map.Increment(SharedMemoryLayout.RequestSequence);
                    var expiry = Environment.TickCount64 + SharedWriterRequests.ExpiryMilliseconds;
                    map.Store(block + SharedMemoryLayout.RequestExpiry, expiry);
                    map.Store(block + SharedMemoryLayout.TenureRequest, ticket);
                    authority.Requests.HasPressure(expiry - 1).Should().BeTrue("the record is live until its expiry");
                    authority.Requests.HasPressure(expiry).Should().BeFalse("it stops counting at its expiry");
                    // An expiry further ahead than one renewal is never trusted (clock skew, torn write).
                    map.Store(block + SharedMemoryLayout.RequestExpiry,
                        Environment.TickCount64 + 10 * SharedWriterRequests.ExpiryMilliseconds);
                    authority.Requests.HasPressure(Environment.TickCount64).Should().BeFalse();
                    map.Store(block + SharedMemoryLayout.RequestExpiry, expiry);

                    SpinWait.SpinUntil(() => Environment.TickCount64 >= expiry, Generous).Should().BeTrue();
                    // The ghost stays in its slot with its ticket. The holder keeps its tenure.
                    holder.Update("docs", new[] { Row(1, 2) }).Should().Be(1);
                    KeepsOneTenure(holder, 3);
                    map.Load(block + SharedMemoryLayout.TenureRequest).Should().Be(ticket);
                }
                finally { map.Zero(block, authority.Header.Stride); }
            }
            using var cold = new LiteDatabase(files.Filename);
            Verify(cold, 2 + Operations);
        }

        [OneFileFact]
        public async Task Requester_killed_while_waiting_does_not_keep_the_holder_yielding()
        {
            using var files = new SharedOneFilePublicationFixture();
            using (var holder = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle })
            {
                holder.Update("docs", new[] { Row(1, 1) }).Should().Be(1);
                var authority = holder.MappedReaderTable.Authority;
                var name = SharedMutexNameFactory.Create(files.Filename, files.Settings.SharedMutexNameStrategy);
                using var turn = SharedMutexFactory.Create(name + ".Turn");
                var turnstile = new SharedMutexTurnstile(turn);
                holder.BeginTrans().Should().BeTrue();
                holder.Update("docs", new[] { Row(1, 2) }).Should().Be(1);
                var pin = holder.Pin;
                long block;
                using (var child = new MvccProcess("one-file-tenure-request", files.Filename, null))
                {
                    // Synchronous waits: the explicit transaction belongs to this thread.
                    child.Expect("requested").GetAwaiter().GetResult();
                    child.Send("go");
                    child.Expect("waiting-main").GetAwaiter().GetResult();
                    block = Block(authority, SlotOf(authority, child.ProcessId));
                    SpinWait.SpinUntil(turnstile.HasWaiter, Generous).Should().BeTrue("the attacher waits at the turnstile");
                    // The holder's probe takes the turnstile for a moment every poll until it has seen a waiter;
                    // a probe from this thread that meets it reads "held". Once it has counted the waiter it
                    // probes no more, and every probe below reads only the attacher.
                    SpinWait.SpinUntil(() => pin.WaiterSeen, Generous).Should().BeTrue("the holder's probe counts the waiting attacher");
                    turnstile.HasWaiter().Should().BeTrue("the attacher still waits at the turnstile");
                    child.Kill(sharedFilesRemainOpen: true).GetAwaiter().GetResult();
                }
                var killed = Environment.TickCount64;
                var expiry = authority.Map.Load(block + SharedMemoryLayout.RequestExpiry);
                authority.Map.Load(block).Should().Be(1, "a killed participant leaves its slot behind");
                expiry.Should().BeLessThanOrEqualTo(killed + SharedWriterRequests.ExpiryMilliseconds,
                    "the last renewal happened before the kill");
                SpinWait.SpinUntil(() => Environment.TickCount64 >= expiry, Generous).Should().BeTrue();
                authority.Requests.HasPressure(Environment.TickCount64).Should().BeFalse("the dead record expired");
                turnstile.HasWaiter().Should().BeFalse("the dead waiter's turnstile is abandoned, not held");
                // The tenure may still end once at this boundary (it saw the waiter while it was alive).
                holder.Pin.Should().BeSameAs(pin, "the transaction keeps the tenure");
                holder.Commit().Should().BeTrue();
                holder.Update("docs", new[] { Row(1, 3) }).Should().Be(1);
                KeepsOneTenure(holder, 4);
            }
            using var cold = new LiteDatabase(files.Filename);
            Verify(cold, 3 + Operations);
        }

        // Operations commits in one tenure: one pin, one core, one WRITE acquisition, also across idle waits.
        private static void KeepsOneTenure(SharedEngine holder, int first)
        {
            var pin = holder.Pin;
            var core = Core(holder);
            var opens = holder.EngineOpens;
            var locks = holder.MappedReaderTable.Authority.Locks.WriteAcquisitions;
            pin.Should().NotBeNull();
            for (var value = first; value < first + Operations; value++)
                holder.Update("docs", new[] { Row(1, value) }).Should().Be(1);
            holder.Pin.Should().BeSameAs(pin, "nobody is waiting");
            Core(holder).Should().BeSameAs(core);
            holder.EngineOpens.Should().Be(opens);
            holder.MappedReaderTable.Authority.Locks.WriteAcquisitions.Should().Be(locks);
            Thread.Sleep(SharedWriterTenure.IdleWaitMilliseconds * 5);
            holder.Pin.Should().BeSameAs(pin);
        }

        private static long Block(SharedMemoryAuthority authority, int slot) =>
            SharedMemoryLayout.Blocks + (long)slot * authority.Header.Stride;

        private static int SlotOf(SharedMemoryAuthority authority, int processId) =>
            Enumerable.Range(0, authority.Header.Processes).Single(slot =>
                authority.Map.Load(Block(authority, slot)) == 1 && authority.Map.Load(Block(authority, slot) + 48) == processId);
    }
}
#endif
