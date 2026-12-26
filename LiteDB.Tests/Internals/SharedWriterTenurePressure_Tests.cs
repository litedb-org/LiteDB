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
using Xunit.Abstractions;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    // Pressure comes from participants that asked. An attached process that asked for
    // nothing costs the writer nothing; one that asks is served within the budget.
    [Collection("SharedOneFilePublication")]
    public class SharedWriterTenurePressure_Tests
    {
        private const int Operations = 64;
        private readonly ITestOutputHelper _output;
        public SharedWriterTenurePressure_Tests(ITestOutputHelper output) => _output = output;

        [OneFileTheory]
        [InlineData("attached")] [InlineData("read")] [InlineData("cursor")]
        public async Task Attached_idle_peer_does_not_end_a_busy_writer_tenure(string state)
        {
            using var files = new SharedOneFilePublicationFixture();
            using (var holder = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle })
            using (var peer = new MvccProcess("one-file-tenure", files.Filename, null))
            {
                holder.Update("docs", new[] { Row(1, 1) }).Should().Be(1);
                await peer.Expect("ready");
                if (state == "read") { peer.Send("read 1"); await peer.Expect("value 1"); }
                if (state == "cursor") { peer.Send("cursor"); await peer.Expect("cursor 1"); }

                // The peer's attach and read each asked for main. From here on it asks for nothing.
                holder.Update("docs", new[] { Row(1, 2) }).Should().Be(1);
                var pin = holder.Pin;
                var core = Core(holder);
                var opens = holder.EngineOpens;
                var locks = holder.MappedReaderTable.Authority.Locks.WriteAcquisitions;
                pin.Should().NotBeNull();
                for (var value = 3; value < 3 + Operations; value++)
                    holder.Update("docs", new[] { Row(1, value) }).Should().Be(1);

                // Tenure count, not time: one pin, one core and one WRITE acquisition for all of them.
                holder.Pin.Should().BeSameAs(pin, "an attached peer that asked for nothing is not pressure");
                Core(holder).Should().BeSameAs(core);
                holder.EngineOpens.Should().Be(opens);
                holder.MappedReaderTable.Authority.Locks.WriteAcquisitions.Should().Be(locks);
                // Several un-pressured holder waits and turnstile probes later it is still the same tenure.
                Thread.Sleep(SharedWriterTenure.IdleWaitMilliseconds * 5);
                holder.Pin.Should().BeSameAs(pin);
                holder.EngineOpens.Should().Be(opens);

                var last = 2 + Operations;
                if (state == "cursor")
                {
                    // The cursor's snapshot predates every later commit and none of its frames went away.
                    peer.Send("drain"); await peer.Expect("drained 159 0");
                }
                // The first thing the peer asks for ends the tenure and shows the last commit.
                peer.Send("read 1"); await peer.Expect("value " + last);
                pin.WaitReleased();
                Core(holder).Should().BeNull("the reader's request required the core, WRITE and main");
                peer.Send("close"); await peer.Expect("done"); await peer.Finish();
            }
            using var cold = new LiteDatabase(files.Filename);
            Verify(cold, 2 + Operations);
        }

        [OneFileFact]
        public async Task Cold_reader_gets_the_writer_to_yield_and_never_reads_older_than_the_last_commit()
        {
            using var files = new SharedOneFilePublicationFixture();
            var last = 0;
            using (var holder = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle })
            using (var peer = new MvccProcess("one-file-tenure", files.Filename, null))
            {
                await peer.Expect("ready");
                // Strict alternation: every read follows an acknowledged commit and a handoff.
                for (var value = 1; value <= 16; value++)
                {
                    holder.Update("docs", new[] { Row(1, value) }).Should().Be(1);
                    holder.EngineOpens.Should().Be(value, "the previous read took the core away");
                    peer.Send("read 1"); await peer.Expect("value " + value);
                    Core(holder).Should().BeNull("a cold reader needs main, so the writer yielded");
                }

                // Under a writer that never pauses: a read may see a commit that has not returned yet,
                // never one older than the last that returned before the read was sent.
                int started = 16, acknowledged = 16, stop = 0;
                Exception failure = null;
                var writer = new Thread(() => failure = Record.Exception(() =>
                {
                    for (var value = 17; value <= 2016 && Volatile.Read(ref stop) == 0; value++)
                    {
                        Volatile.Write(ref started, value);
                        holder.Update("docs", new[] { Row(1, value) }).Should().Be(1);
                        Volatile.Write(ref acknowledged, value);
                    }
                })) { IsBackground = true };
                writer.Start();
                var previous = 16;
                try
                {
                    for (var read = 0; read < 24; read++)
                    {
                        var before = Volatile.Read(ref acknowledged);
                        peer.Send("read 1");
                        var line = await peer.ReadLine(TimeSpan.FromSeconds(20));
                        var after = Volatile.Read(ref started);
                        line.Should().StartWith("value ");
                        var seen = int.Parse(line.Substring(6));
                        seen.Should().BeInRange(before, after, "no read is older than the last acknowledged commit");
                        seen.Should().BeGreaterThanOrEqualTo(previous);
                        previous = seen;
                    }
                }
                finally { Volatile.Write(ref stop, 1); }
                writer.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
                failure.Should().BeNull();
                last = Volatile.Read(ref acknowledged);
                peer.Send("read 1"); await peer.Expect("value " + last);
                peer.Send("close"); await peer.Expect("done"); await peer.Finish();
            }
            using var cold = new LiteDatabase(files.Filename);
            Verify(cold, last);
        }

        [OneFileFact]
        public async Task Published_request_ends_a_busy_tenure_within_the_operation_budget()
        {
            using var files = new SharedOneFilePublicationFixture();
            var writes = 0;
            using (var holder = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle })
            {
                holder.Update("docs", new[] { Row(1, 1) }).Should().Be(1);
                var authority = holder.MappedReaderTable.Authority;
                var stop = 0;
                var log = new List<(bool Requested, int Opens)>();
                Exception failure = null;
                var writer = new Thread(() => failure = Record.Exception(() =>
                {
                    // The cap only ends a run in which the requester was starved.
                    for (var value = 2; value <= 20000 && Volatile.Read(ref stop) == 0; value++)
                    {
                        // The unexpired record is what the writer's tenure can see.
                        var seen = RemoteTickets(authority).Any(block =>
                        {
                            var left = authority.Map.Load(block + SharedMemoryLayout.RequestExpiry) - Environment.TickCount64;
                            return left > 0 && left <= SharedWriterRequests.ExpiryMilliseconds;
                        });
                        holder.Update("docs", new[] { Row(1, value) }).Should().Be(1);
                        log.Add((seen, holder.EngineOpens));
                        Volatile.Write(ref writes, value);
                    }
                })) { IsBackground = true };
                writer.Start();
                using var requester = new MvccProcess("one-file-tenure-request", files.Filename, null);
                try
                {
                    await requester.Expect("requested");
                    requester.Send("go"); await requester.Expect("waiting-main");
                    // The writer never stops asking, yet the requester's older ticket goes first.
                    await requester.Expect("ready");
                    var served = Volatile.Read(ref writes);
                    SpinWait.SpinUntil(() => Volatile.Read(ref writes) >= served + 3, TimeSpan.FromSeconds(20))
                        .Should().BeTrue("the writer comes back after the requester");
                }
                finally { Volatile.Write(ref stop, 1); }
                writer.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
                failure.Should().BeNull();
                writes.Should().BeLessThan(20000, "the requester was served while the writer was still busy");

                // Operations that began while the request was continuously visible and still ran in the
                // tenure that was current when it appeared: at most the budget. (A requester stalled past
                // its expiry interrupts the pressure and restarts the budget; that ends the count.)
                var first = log.FindIndex(entry => entry.Requested);
                first.Should().BeGreaterThan(0, "the writer was busy before and after the request appeared");
                var tenure = log[first - 1].Opens;
                log.Skip(first).TakeWhile(entry => entry.Requested && entry.Opens == tenure).Count()
                    .Should().BeLessThanOrEqualTo(SharedWriterTenure.TransactionBudget);
                log.Last().Opens.Should().BeGreaterThan(tenure, "the tenure ended and the writer came back after the requester");
                requester.Send("write 901"); await requester.Expect("wrote 901");
                requester.Send("close"); await requester.Expect("done"); await requester.Finish();
            }
            using var cold = new LiteDatabase(files.Filename);
            Verify(cold, writes);
            cold.GetCollection("tenure").FindAll().Select(d => d["_id"].AsInt32).Should().Equal(901);
        }

        [OneFileFact]
        public void Requesters_are_served_in_the_order_of_their_tickets()
        {
            using var files = new SharedOneFilePublicationFixture();
            using (var holder = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle })
            {
                // An open transaction keeps the tenure while both requests are published. It completes
                // on the thread that began it, so this test never awaits.
                holder.BeginTrans(); holder.Update("docs", new[] { Row(1, 1) });
                var authority = holder.MappedReaderTable.Authority;
                long Ticket(long block) => authority.Map.Load(block + SharedMemoryLayout.TenureRequest);

                using var older = new MvccProcess("one-file-tenure-request", files.Filename, null);
                Wait(older.Expect("requested"));
                var olderBlock = RemoteTickets(authority).Single();
                using var younger = new MvccProcess("one-file-tenure-request", files.Filename, null);
                Wait(younger.Expect("requested"));
                var youngerBlock = RemoteTickets(authority).Single(block => block != olderBlock);
                // A request keeps the ticket its publication took, also when its record lapses before
                // the younger one is published, so publication order is ticket order.
                long olderTicket = Ticket(olderBlock), youngerTicket = Ticket(youngerBlock);
                olderTicket.Should().BeLessThan(youngerTicket);
                ServeInTicketOrder(files, holder, older, olderBlock, olderTicket, younger, youngerBlock, youngerTicket);
            }
            using var cold = new LiteDatabase(files.Filename);
            Verify(cold, 1);
            cold.GetCollection("tenure").FindAll().Select(d => d["_id"].AsInt32).OrderBy(id => id).Should().Equal(921, 922);
        }

        [OneFileFact]
        public void Requester_whose_renewal_ran_late_keeps_its_ticket_and_is_served_first()
        {
            using var files = new SharedOneFilePublicationFixture();
            using (var holder = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle })
            {
                holder.BeginTrans(); holder.Update("docs", new[] { Row(1, 1) });
                var authority = holder.MappedReaderTable.Authority;
                long Ticket(long block) => authority.Map.Load(block + SharedMemoryLayout.TenureRequest);
                long Expiry(long block) => authority.Map.Load(block + SharedMemoryLayout.RequestExpiry);

                using var older = new MvccProcess("one-file-tenure-request", files.Filename, null);
                Wait(older.Expect("requested"));
                var olderBlock = RemoteTickets(authority).Single();
                var olderTicket = Ticket(olderBlock);
                // The older requester keeps waiting while its renewal does not run, as on a starved
                // thread pool (hosted macOS runners): its record lapses.
                older.Send("stall"); Wait(older.Expect("stalled"));
                SpinWait.SpinUntil(() => Environment.TickCount64 > Expiry(olderBlock) + 10, TimeSpan.FromSeconds(5))
                    .Should().BeTrue("a record nobody renews expires");
                authority.Requests.HasPressure(Environment.TickCount64).Should().BeFalse("a lapsed record reserves no turn");

                // A younger request is published while the older record is lapsed.
                using var younger = new MvccProcess("one-file-tenure-request", files.Filename, null);
                Wait(younger.Expect("requested"));
                var youngerBlock = RemoteTickets(authority).Single(block => block != olderBlock);
                var youngerTicket = Ticket(youngerBlock);
                youngerTicket.Should().BeGreaterThan(olderTicket);
                Ticket(olderBlock).Should().Be(olderTicket, "a lapsed record is not withdrawn");

                // The renewal runs again, late. The request is the same one, so it keeps its ticket.
                older.Send("renew"); Wait(older.Expect("renewing"));
                SpinWait.SpinUntil(() =>
                {
                    var left = Expiry(olderBlock) - Environment.TickCount64;
                    return left > 0 && left <= SharedWriterRequests.ExpiryMilliseconds;
                }, TimeSpan.FromSeconds(5)).Should().BeTrue("the late renewal revives the record");
                Ticket(olderBlock).Should().Be(olderTicket, "a requester whose renewal ran late keeps its ticket and its place");
                authority.Map.Load(SharedMemoryLayout.RequestSequence).Should().Be(youngerTicket, "the revival took no new ticket");
                authority.Requests.HasPressure(Environment.TickCount64).Should().BeTrue();

                ServeInTicketOrder(files, holder, older, olderBlock, olderTicket, younger, youngerBlock, youngerTicket);
            }
            using var cold = new LiteDatabase(files.Filename);
            Verify(cold, 1);
            cold.GetCollection("tenure").FindAll().Select(d => d["_id"].AsInt32).OrderBy(id => id).Should().Equal(921, 922);
        }

        // Samples request records on its own thread and reports the first sign that one lapsed. A
        // record is live at time t when t < its expiry. Between two samples (t1, e1) and (t2, e2),
        // each time taken after reading the record, it stayed live if t2 < e1, or if the last renewal
        // (e2 - ExpiryMilliseconds: a renewal stores its own clock plus the expiry) came before e1 and
        // e2 > t2. Anything else is reported, so a slow sampler can only report too much.
        private sealed class LapseWatch : IDisposable
        {
            private readonly Thread _thread;
            private int _stop;
            private string _lapse;
            internal LapseWatch(SharedMemoryAuthority authority, params (long Block, long Ticket)[] records)
            {
                _thread = new Thread(() =>
                {
                    var last = new long[records.Length];
                    while (Volatile.Read(ref _stop) == 0)
                    {
                        for (var i = 0; i < records.Length; i++)
                        {
                            // Expiry before ticket: retirement clears the ticket before the expiry.
                            var expiry = authority.Map.Load(records[i].Block + SharedMemoryLayout.RequestExpiry);
                            var ticket = authority.Map.Load(records[i].Block + SharedMemoryLayout.TenureRequest);
                            var at = Environment.TickCount64;
                            // The first retirement decides the order; nothing after it matters.
                            if (ticket == 0) return;
                            string lapse = null;
                            if (ticket != records[i].Ticket) lapse = $"ticket {records[i].Ticket} became {ticket}";
                            else if (expiry <= at || expiry - at > SharedWriterRequests.ExpiryMilliseconds)
                                lapse = $"expiry {expiry} at {at}";
                            else if (last[i] != 0 && at >= last[i] && expiry - SharedWriterRequests.ExpiryMilliseconds >= last[i])
                                lapse = $"renewed at {expiry - SharedWriterRequests.ExpiryMilliseconds}, not before the expiry {last[i]}";
                            if (lapse != null)
                            {
                                _lapse = $"ticket {records[i].Ticket}: {lapse}";
                                return;
                            }
                            last[i] = expiry;
                        }
                        Thread.Sleep(1);
                    }
                }) { IsBackground = true };
                _thread.Start();
            }
            /// <summary>Stops watching; returns the first lapse seen, or null.</summary>
            internal string Stop()
            {
                Volatile.Write(ref _stop, 1);
                _thread.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
                return _lapse;
            }
            public void Dispose() => Stop();
        }

        private static void Wait(Task task) => task.GetAwaiter().GetResult();

        // Releases the younger requester first, then the older one, ends the holder's transaction
        // and checks that the lower live ticket is served first; both then attach and write.
        private void ServeInTicketOrder(SharedOneFilePublicationFixture files, SharedEngine holder,
            MvccProcess older, long olderBlock, long olderTicket, MvccProcess younger, long youngerBlock, long youngerTicket)
        {
            var authority = holder.MappedReaderTable.Authority;
            long Ticket(long block) => authority.Map.Load(block + SharedMemoryLayout.TenureRequest);
            // A lapse matters from the moment the younger one may scan for older tickets until the
            // first retirement decides the order, so watch both records for all of that time.
            using var watch = new LapseWatch(authority, (olderBlock, olderTicket), (youngerBlock, youngerTicket));
            // Release the younger one first: only its ticket decides its turn. Were it admitted
            // regardless, it would be queued at the turnstile before the older one is released.
            var name = SharedMutexNameFactory.Create(files.Filename, files.Settings.SharedMutexNameStrategy);
            using (var turn = SharedMutexFactory.Create(name + ".Turn"))
            {
                var turnstile = new SharedMutexTurnstile(turn);
                younger.Send("go");
                SpinWait.SpinUntil(turnstile.HasWaiter, TimeSpan.FromMilliseconds(300));
            }
            older.Send("go");
            holder.Commit().Should().BeTrue();

            // A ticket is retired when its attach (its native acquisition and validation) returns.
            // Ticket order is promised among records that stay live. A requester that misses its
            // 100 ms expiry (hosted macOS runners do this to a paused child) reserves no turn while
            // its record is lapsed, so a younger one may be admitted then; it keeps its ticket when
            // its renewal resumes, and one that lapsed while already queued at the turnstile keeps
            // its place there. So the order is checked only when neither record lapsed or changed
            // while both waited. A lapse that a revival ends leaves the ticket unchanged, so it is
            // seen only by watching the expiry (LapseWatch), not by comparing tickets afterwards.
            bool Live(long block, long ticket)
            {
                var left = authority.Map.Load(block + SharedMemoryLayout.RequestExpiry) - Environment.TickCount64;
                var now = Ticket(block);
                return now == 0 || (now == ticket && left > 0 && left <= SharedWriterRequests.ExpiryMilliseconds);
            }
            long olderNow = 0, youngerNow = 0;
            var lapsed = false;
            SpinWait.SpinUntil(() =>
            {
                lapsed |= !Live(olderBlock, olderTicket) | !Live(youngerBlock, youngerTicket);
                youngerNow = Ticket(youngerBlock); olderNow = Ticket(olderBlock);
                return olderNow == 0 || youngerNow == 0;
            }, TimeSpan.FromSeconds(20)).Should().BeTrue();
            var watched = watch.Stop();
            lapsed |= watched != null;
            var olderFirst = olderNow == 0;
            // Say which it was: a run in which a record lapsed checks no order and must not
            // read as a pass of the FIFO claim.
            _output.WriteLine(lapsed
                ? $"ORDER NOT CHECKED: a request record lapsed or was republished (older first: {olderFirst}; {watched ?? "sampled"})"
                : $"order checked: tickets {olderTicket} < {youngerTicket}, older first: {olderFirst}");
            if (!lapsed) olderFirst.Should().BeTrue("the lower live ticket is served first");
            (olderFirst ? youngerNow : olderNow).Should().NotBe(0, "the other requester was still waiting then");
            var (first, second) = olderFirst ? (older, younger) : (younger, older);
            Wait(first.Expect("waiting-main")); Wait(first.Expect("ready"));
            Wait(second.Expect("waiting-main")); Wait(second.Expect("ready"));
            older.Send("write 921"); Wait(older.Expect("wrote 921"));
            younger.Send("write 922"); Wait(younger.Expect("wrote 922"));
            foreach (var peer in new[] { older, younger })
            {
                peer.Send("close"); Wait(peer.Expect("done")); Wait(peer.Finish());
            }
        }

        // Blocks of other Ready participants that currently publish a writer request.
        private static long[] RemoteTickets(SharedMemoryAuthority authority) =>
            Enumerable.Range(0, authority.Header.Processes).Where(slot => slot != authority.Slot)
                .Select(slot => SharedMemoryLayout.Blocks + (long)slot * authority.Header.Stride)
                .Where(block => authority.Map.Load(block) == 1 &&
                    authority.Map.Load(block + SharedMemoryLayout.TenureRequest) > 0).ToArray();
    }
}
#endif
