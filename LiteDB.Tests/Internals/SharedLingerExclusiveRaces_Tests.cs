#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    /// <summary>
    /// Shared linger slice S4, forced schedules of the exclusive handoff (design v2.3 7.3-7.7: X6, X7,
    /// X11, the deadline): what the requester's coordination lock (DMS) protects, the release tail
    /// after the last idle peer left, and that waiting holds no process-wide lock.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerExclusiveRaces_Tests : SharedLingerExclusiveFixture
    {
        public SharedLingerExclusiveRaces_Tests(ITestOutputHelper output) : base(output) { }

        private static LiteDatabase Direct(string filename) =>
            new LiteDatabase(new ConnectionString { Filename = filename, Connection = ConnectionType.Direct });

        // X6, X7 (D3, H4): while a requester holds its mapping and shared DMS, the idle process leaves
        // without retiring the authority, and a Shared opener with a smaller requested capacity
        // attaches to the live authority: the file is not shrunk, nobody fails, and the requester then
        // finds a process in use and is refused.
        [OneFileFact]
        public void Requester_holding_its_mapping_never_lets_a_bootstrap_shrink_the_file()
        {
            Seed();
            var table = IdleTable();
            var shm = SharedMemoryAuthority.PathFor(Filename);
            var length = new FileInfo(shm).Length;
            var requester = Requester();
            requester.Send("hold:mapped").GetAwaiter().GetResult().Should().Be("holding");
            requester.Send("direct").GetAwaiter().GetResult().Should().Be("at:mapped");
            table.ReleaseIdle().Should().BeTrue();
            table.Closed.Should().BeTrue();
            var smaller = Connection(0);
            smaller.SharedProcessCapacity = 4;
            smaller.SharedMemorySize = 1024 * 1024;
            using (var db = new LiteDatabase(smaller))
            {
                Docs(db).Should().Equal("1=saved");
                new FileInfo(shm).Length.Should().Be(length, "a live authority is never reset or resized");
                var result = new SharedLingerExclusiveRequester.Result(requester.Send("go").GetAwaiter().GetResult());
                Report(result);
                result.Ok.Should().BeFalse(result.Line);
                result.Outcome.Should().Be("in-use", "the opener attached while the requester held DMS");
            }
            new FileInfo(shm).Length.Should().Be(length);
        }

        // X7 (H4): the requester looks at a map the idle process retired a moment ago, while a Shared
        // opener arrives. It never keeps DMS on a map that is not Ready, so the opener succeeds.
        [OneFileFact]
        public async Task Opener_arriving_while_a_requester_meets_a_retired_authority_succeeds()
        {
            Seed();
            var peer = StartPeer(Lingering);
            peer.Do("open");
            peer.Do("read");
            peer.Do("close");
            var requester = Requester();
            requester.Send("hold:refused").GetAwaiter().GetResult().Should().Be("holding");
            requester.Send("hold:dms").GetAwaiter().GetResult().Should().Be("holding");
            requester.Send("direct").GetAwaiter().GetResult().Should().Be("at:refused");
            peer.Do("release"); // the drain is alone: it retires the authority and leaves
            requester.Send("go").GetAwaiter().GetResult().Should().Be("at:dms");
            BootstrapFree().Should().BeFalse("the requester holds the bootstrap mutex at this stage");
            var opener = Task.Run(() =>
            {
                using var db = new LiteDatabase(Connection(0));
                return Docs(db);
            });
            await Task.Delay(200);
            var reply = requester.Send("go");
            (await opener).Should().Equal(new[] { "1=saved" }, "the opener is never refused for a map that is not Ready");
            var result = new SharedLingerExclusiveRequester.Result(await reply);
            Report(result);
            result.Outcome.Should().Be("no-authority", "a retired map is not kept: there is nobody to ask");
        }

        // 7.4 deadline: a lingering peer that stays idle and never ticks (its interval is long, so it
        // is never overdue) makes the requester give up at its deadline, naming the peer.
        [OneFileFact]
        public void Requester_gives_up_at_its_deadline_when_a_lingering_peer_never_ticks()
        {
            Seed();
            var peer = StartPeer(Lingering);
            peer.Do("open");
            peer.Do("read");
            peer.Do("close");
            peer.Do("freeze");
            SharedExclusiveRequest.Deadline = TimeSpan.FromSeconds(1);
            try
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                Action open = () => new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Direct }).Dispose();
                open.Should().Throw<IOException>().Which.Message.Should().Contain("did not leave within 1000 ms");
                watch.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(900));
                watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4), "the deadline bounds the wait");
                SharedExclusiveRequest.LastOutcome.Should().Be("timeout");
            }
            finally { peer.Do("thaw"); }
            peer.Exit();
        }

        // X11 on every platform: a leaving participant clears its slot and drops DMS and the bootstrap
        // mutex before it releases native admission (on Windows the lock release also trails the close).
        // The requester (this process) keeps retrying through that tail: here the idle process stops
        // just before it releases native admission and is then killed, which releases it.
        [OneFileFact]
        public async Task Requester_retries_through_the_release_tail_after_the_last_idle_peer_left()
        {
            Seed();
            var peer = StartPeer(Lingering);
            peer.Do("open");
            peer.Do("read");
            peer.Do("close");
            peer.Do("hold:final:admission-release");
            SharedExclusiveRequest.ReleaseTail = TimeSpan.FromSeconds(10);
            SharedExclusiveRequest.LastOutcome = null;
            var direct = Task.Run(() =>
            {
                using var db = Direct(Filename);
                return Docs(db);
            });
            peer.Reply("at:admission-release");
            await Task.Delay(100);
            direct.IsCompleted.Should().BeFalse("the idle process still holds native admission");
            peer.Kill();
            (await direct).Should().Equal("1=saved");
            SharedExclusiveRequest.LastOutcome.Should().Be("acquired");
            SharedExclusiveRequest.LastTailMilliseconds.Should().BeGreaterThanOrEqualTo(0, "the open was acquired in the release tail");
        }

        // X9 / R3, forced: maintenance in another process can become the only participant (bootstrap
        // mutex, exclusive DMS) while the idle process that left still holds native admission. It waits for that too, so the
        // replacement that follows never meets it.
        [OneFileFact]
        public async Task Rebuild_waits_until_the_leaving_process_released_its_native_admission()
        {
            Seed(index: 5);
            var table = IdleTable();
            using var reached = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                if (stage != "admission-release" || reached.IsSet) return;
                reached.Set();
                resume.Wait(TimeSpan.FromSeconds(20));
            };
            var requester = Requester();
            requester.Send("tail:20000").GetAwaiter().GetResult().Should().Be("tail:20000");
            var reply = requester.Send("rebuild");
            reached.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the idle process was asked and left DMS and the bootstrap mutex");
            await Task.Delay(300);
            if (reply.IsCompleted) resume.Set();
            reply.IsCompleted.Should().BeFalse("native admission is still held here: " + (reply.IsCompleted ? reply.Result : ""));
            resume.Set();
            var result = new SharedLingerExclusiveRequester.Result(await reply);
            Report(result);
            result.Ok.Should().BeTrue(result.Line);
            result.Outcome.Should().Be("acquired");
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
            DocsNow().Should().HaveCount(6);
        }

        // T1 (review r-linger-s4, F7): a process killed while in use leaves its slot Ready with marker 0,
        // and its liveness byte is released. Next to it this process lingers. The requester trusts a
        // marker only on a live slot: the dead slot is not "a peer in use", so the handoff succeeds.
        [OneFileFact]
        public void Dead_slot_left_ready_never_makes_a_live_idle_peer_look_in_use()
        {
            Seed();
            var table = IdleTable();
            var peer = StartPeer(0);
            peer.Do("open");
            var map = table.Authority.Map;
            var stride = table.Authority.Header.Stride;
            int dead = -1;
            for (var slot = 0; slot < table.Authority.Header.Processes && dead < 0; slot++)
                if (slot != table.Authority.Slot && map.Load(SharedMemoryLayout.Blocks + (long)slot * stride) == 1) dead = slot;
            dead.Should().BeGreaterThanOrEqualTo(0, "the peer claimed a slot");
            peer.Kill(othersAttached: true);
            SpinWait.SpinUntil(() => !table.Authority.Locks.IsLive(dead), TimeSpan.FromSeconds(10)).Should().BeTrue("a killed owner loses its liveness byte");
            var block = SharedMemoryLayout.Blocks + (long)dead * stride;
            map.Load(block).Should().Be(1, "a killed process never clears its slot");
            map.Load(block + SharedMemoryLayout.IdleUntil).Should().Be(0, "it was in use when it died");
            table.Idle.Should().BeTrue();
            var result = Requester().Do("direct");
            Report(result);
            result.Ok.Should().BeTrue(result.Line);
            result.Outcome.Should().Be("acquired", "only a live slot can be a peer in use");
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
        }

        // N1 (review r-linger-s4, deviation 3): on a slot that is not live, a marker counts as "recently
        // left" (so a refusal retries through the release tail) only when it is in the recent past: a
        // leaver's marker is its drain start. A future marker (a peer that died while idle, another
        // boot's clock in a reused map) or a zero one does not. Scanned on this process's live map.
        [OneFileFact]
        public void Only_a_recent_past_marker_on_a_slot_that_is_not_live_counts_as_recently_left()
        {
            Seed();
            var table = IdleTable();
            var authority = table.Authority;
            var slot = authority.Header.Processes - 1;
            slot.Should().NotBe(authority.Slot);
            var marker = SharedMemoryLayout.Blocks + (long)slot * authority.Header.Stride + SharedMemoryLayout.IdleUntil;
            authority.Map.Load(SharedMemoryLayout.Blocks + (long)slot * authority.Header.Stride).Should().Be(0, "a free slot");
            // The requester's own view of the map, as a participant sees it; this process's slot is its own.
            var view = new SharedExclusiveRequestView(authority.Map, authority.Header, authority.Locks.IsLive, authority.Slot);
            try
            {
                bool RecentlyLeft(long value)
                {
                    authority.Map.Store(marker, value);
                    return SharedExclusiveRequest.Scan(view).RecentlyLeft;
                }
                var now = SharedIdleTicker.Now;
                RecentlyLeft(now - 100).Should().BeTrue("a drain that started 100 ms ago");
                RecentlyLeft(0).Should().BeFalse("no marker");
                RecentlyLeft(now + 60000).Should().BeFalse("a deadline in the future is not a leaver's drain start");
                RecentlyLeft(now - SharedExclusiveRequest.RecentlyLeftMilliseconds - 1000).Should().BeFalse("too old");
            }
            finally { authority.Map.Store(marker, 0); }
        }

        // A requester waits outside the Direct host registry: a Direct open of another database in the
        // same process does not queue behind it.
        [OneFileFact]
        public async Task Waiting_requester_does_not_hold_the_direct_host_registry()
        {
            Seed();
            var peer = StartPeer(Lingering);
            peer.Do("open");
            peer.Do("read");
            peer.Do("close");
            peer.Do("freeze");
            var other = Path.Combine(_directory, "other.db");
            using (var db = Direct(other)) db.GetCollection("docs").Insert(Row(5, "other"));
            SharedExclusiveRequest.Deadline = TimeSpan.FromSeconds(3);
            try
            {
                using var asked = new ManualResetEventSlim();
                SharedExclusiveRequest.ExclusiveRequestStage = stage => { if (stage == "requested") asked.Set(); };
                var waiting = Task.Run(() => Direct(Filename).Dispose());
                asked.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("the requester waits for the lingering peer");
                var unrelated = Task.Run(() =>
                {
                    using var db = Direct(other);
                    return Docs(db);
                });
                (await Task.WhenAny(unrelated, Task.Delay(TimeSpan.FromSeconds(2)))).Should().BeSameAs(unrelated,
                    "no process-wide lock is held while waiting for a lingering peer");
                (await unrelated).Should().Equal("5=other");
                Func<Task> refused = () => waiting;
                await refused.Should().ThrowAsync<IOException>("the peer never ticks");
            }
            finally { peer.Do("thaw"); }
            peer.Exit();
        }
    }
}
#endif
