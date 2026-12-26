#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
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
    /// Shared linger slice S4 (design v2.3 section 7, tests X1-X9, X11, X12): an exclusive operation
    /// in another process asks a process that only lingers to leave and waits, at most 5 s; a
    /// process in use is never asked. Here this process lingers (its ticker can be held) and a child
    /// requests (harness mode one-file-exclusive), or the other way round.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerExclusiveHandoff_Tests : SharedLingerExclusiveFixture
    {
        public SharedLingerExclusiveHandoff_Tests(ITestOutputHelper output) : base(output) { }

        // X1, X11: an exclusive opener elsewhere succeeds after the idle process left, within the bound.
        // On Windows the reply records the lock-release tail the retry covered.
        [OneFileFact]
        public void Direct_open_elsewhere_succeeds_after_the_idle_process_leaves()
        {
            Seed();
            var table = IdleTable();
            var requester = Requester();
            var result = requester.Do("direct");
            Report(result);
            result.Ok.Should().BeTrue(result.Line);
            result.Outcome.Should().Be("acquired", "the open was refused by the idle process and then acquired");
            result.Increments.Should().BeGreaterThan(0);
            result.Milliseconds.Should().BeLessThan(5000, "the request waits at most 5 s");
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue("the idle process left");
            Closed(requester);
            DocsNow().Should().Equal("1=saved");
        }

        // X2: a process in use is never asked: refused at once, as before linger.
        [OneFileFact]
        public void Direct_open_elsewhere_is_refused_at_once_while_the_process_is_in_use()
        {
            Seed();
            using var db = new LiteDatabase(Connection(Lingering));
            Docs(db).Should().Contain("1=saved");
            var table = Engine(db).MappedReaderTable;
            var before = table.ExclusiveSequenceWord;
            var result = Requester().Do("direct");
            Report(result);
            result.Ok.Should().BeFalse(result.Line);
            result.Type.Should().Be(nameof(IOException));
            result.Outcome.Should().Be("in-use");
            result.Increments.Should().Be(0, "a process in use is never asked");
            result.Milliseconds.Should().BeLessThan(2000, "no waiting for a process in use");
            table.ExclusiveSequenceWord.Should().Be(before);
            db.GetCollection("docs").Insert(Row(2));
            Docs(db).Should().Equal("1=saved", "2=saved");
        }

        // X3: an opener in the idle process adopts first: the requester is refused, the opener's work completes.
        [OneFileFact]
        public async Task Opener_in_the_idle_process_wins_against_a_waiting_requester()
        {
            Seed();
            var table = IdleTable();
            var before = table.ExclusiveSequenceWord;
            var requester = Requester();
            Task<string> reply;
            using (var hold = new SharedLingerTickHold(table))
            {
                reply = requester.Send("direct");
                SpinWait.SpinUntil(() => table.ExclusiveSequenceWord != before, TimeSpan.FromSeconds(10)).Should().BeTrue("the requester asks");
                using (var db = new LiteDatabase(Connection(Lingering)))
                {
                    Engine(db).MappedReaderTable.Should().BeSameAs(table, "the opener adopted the idle participant");
                    db.GetCollection("docs").Insert(Row(2));
                    var result = new SharedLingerExclusiveRequester.Result(await reply);
                    Report(result);
                    result.Ok.Should().BeFalse(result.Line);
                    result.Outcome.Should().Be("in-use", "the opener won the participant");
                    Docs(db).Should().Equal("1=saved", "2=saved");
                }
                hold.Release();
            }
            DocsNow().Should().Equal("1=saved", "2=saved");
        }

        // X4, first half: the requester dies while it waits. The idle process drains (as at an early
        // expiry), a later opener is unaffected and the data is intact.
        [OneFileFact]
        public void Killed_requester_leaves_no_hang_and_the_idle_process_drains()
        {
            Seed();
            var table = IdleTable();
            var before = table.ExclusiveSequenceWord;
            var requester = Requester();
            using (var hold = new SharedLingerTickHold(table))
            {
                requester.Send("direct");
                SpinWait.SpinUntil(() => table.ExclusiveSequenceWord != before, TimeSpan.FromSeconds(10)).Should().BeTrue("the requester asks");
                requester.Kill();
                hold.Release();
                SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue("the request was seen");
            }
            DocsNow().Should().Equal("1=saved");
            var later = Requester().Do("direct");
            later.Ok.Should().BeTrue(later.Line);
            later.Outcome.Should().Be("none", "nobody lingers any more");
        }

        // Under Native AOT on Unix a Direct open cannot take the peer's bootstrap mutex to ask it to leave:
        // it gets the admission refusal (not the Shared-mode PlatformNotSupportedException) and asks nobody.
        [OneFileFact]
        public void Direct_open_under_unix_native_aot_keeps_the_refusal_of_a_lingering_peer()
        {
            if (DatabaseFileIdentity.Windows) return;
            Seed();
            var peer = StartPeer(Lingering);
            peer.Do("open");
            peer.Do("close");
            SharedExclusiveRequest.LastOutcome = null;
            SharedMutexFactory.SimulateUnixNativeAot.Value = true;
            Exception refused;
            try
            {
                Action open = () => { using var db = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Direct }); };
                refused = open.Should().Throw<IOException>().Which;
            }
            finally { SharedMutexFactory.SimulateUnixNativeAot.Value = false; }
            NativeAdmission.IsRefusedByAnotherProcess(refused).Should().BeTrue(refused.ToString());
            refused.Message.Should().Contain("is not asked to leave");
            SharedExclusiveRequest.LastOutcome.Should().Be("unsupported");

            using (var db = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Direct }))
                Docs(db).Should().Equal("1=saved");
            SharedExclusiveRequest.LastOutcome.Should().Be("acquired", "with Shared support the same open asks the peer to leave");
        }

        // An account without a directory for named mutexes (a container with a numeric user) cannot ask either.
        [OneFileFact]
        public void Direct_open_without_a_named_mutex_store_keeps_the_refusal_of_a_lingering_peer()
        {
            if (DatabaseFileIdentity.Windows) return;
            Seed();
            var peer = StartPeer(Lingering);
            peer.Do("open");
            peer.Do("close");
            SharedMutexFactory.SimulateNoMutexStore.Value = true;
            try
            {
                Action open = () => { using var db = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Direct }); };
                var refused = open.Should().Throw<IOException>().Which;
                NativeAdmission.IsRefusedByAnotherProcess(refused).Should().BeTrue(refused.ToString());
            }
            finally { SharedMutexFactory.SimulateNoMutexStore.Value = false; }
        }

        // X4, second half: the idle process dies during its drain. The requester (this process) gets in
        // once its locks are gone and recovers as after any crash; nothing is lost.
        [OneFileFact]
        public async Task Idle_process_killed_during_its_drain_lets_the_requester_in()
        {
            Seed();
            var peer = StartPeer(Lingering);
            peer.Do("open");
            peer.Do("write:2");
            peer.Do("hold:final:begin");
            peer.Do("close");
            var overdue = SharedExclusiveRequest.OverdueMilliseconds;
            SharedExclusiveRequest.OverdueMilliseconds = 30000; // the drain is held here, not frozen
            try
            {
                SharedExclusiveRequest.LastOutcome = null;
                var direct = Task.Run(() =>
                {
                    using var db = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Direct });
                    return Docs(db);
                });
                peer.Reply("at:begin");
                peer.Kill();
                (await direct).Should().Equal("1=saved", "2=peer");
                SharedExclusiveRequest.LastOutcome.Should().Be("acquired");
            }
            finally { SharedExclusiveRequest.OverdueMilliseconds = overdue; }
        }

        // X5: two requesters, one idle process: exactly one acquires.
        [OneFileFact]
        public async Task Two_requesters_exactly_one_acquires()
        {
            Seed();
            var table = IdleTable();
            var before = table.ExclusiveSequenceWord;
            var first = Requester();
            var second = Requester();
            Task<string>[] replies;
            using (var hold = new SharedLingerTickHold(table))
            {
                replies = new[] { first.Send("direct"), second.Send("direct") };
                SpinWait.SpinUntil(() => table.ExclusiveSequenceWord - before >= 4, TimeSpan.FromSeconds(10)).Should().BeTrue("both ask");
                hold.Release();
            }
            var results = (await Task.WhenAll(replies)).Select(line => new SharedLingerExclusiveRequester.Result(line)).ToArray();
            foreach (var result in results) Report(result);
            results.Count(result => result.Ok).Should().Be(1, "exactly one acquires");
            results.Single(result => !result.Ok).Type.Should().Be(nameof(IOException));
            Closed(results[0].Ok ? first : second);
        }

        // X8: an idle process that never ticks: the requester fails by the overdue rule, before 5 s.
        [OneFileFact]
        public void Requester_fails_by_the_overdue_rule_when_the_idle_process_never_ticks()
        {
            Seed();
            var table = IdleTable(linger: 300);
            using (var hold = new SharedLingerTickHold(table))
            {
                var result = Requester().Do("direct");
                Report(result);
                result.Ok.Should().BeFalse(result.Line);
                result.Type.Should().Be(nameof(IOException));
                result.Outcome.Should().Be("overdue");
                result.Message.Should().Contain("did not leave when asked");
                result.Milliseconds.Should().BeLessThan(5000);
                hold.Release();
            }
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
        }

        // X9 (R3): Rebuild in another process (a participant) against an idle process: the idle
        // process is asked to leave; the rebuild keeps every indexed document.
        [OneFileFact]
        public void Rebuild_in_another_process_succeeds_against_an_idle_process()
        {
            Seed(index: 20);
            var table = IdleTable();
            var result = Requester().Do("rebuild");
            Report(result);
            result.Ok.Should().BeTrue(result.Line);
            result.Outcome.Should().Be("acquired");
            table.Closed.Should().BeTrue();
            // The requester process is still alive: every bootstrap try of its wait was given back.
            BootstrapFree().Should().BeTrue("a maintenance that waited holds no bootstrap mutex afterwards");
            using var db = new LiteDatabase(Connection(0));
            var docs = db.GetCollection("docs");
            db.GetCollection("$indexes").Find(Query.EQ("collection", "docs")).Select(index => index["name"].AsString)
                .Should().Contain("value");
            docs.Count(Query.EQ("value", "saved")).Should().Be(1);
            for (var i = 0; i < 20; i++)
                docs.FindOne(Query.EQ("value", "indexed-" + i + new string('p', 500)))["_id"].AsInt32.Should().Be(100 + i);
        }

        // R2: a legacy-family Shared open elsewhere is refused by the mapped family's claim of the idle
        // process; it asks that process to leave and opens.
        [OneFileFact]
        public void Legacy_family_open_elsewhere_succeeds_after_the_idle_process_leaves()
        {
            Seed();
            var table = IdleTable();
            var requester = Requester();
            var result = requester.Do("legacy");
            Report(result);
            result.Ok.Should().BeTrue(result.Line);
            result.Outcome.Should().Be("acquired");
            table.Closed.Should().BeTrue();
            Closed(requester);
        }

        // R4: an offline upgrade of legacy remnants elsewhere needs exclusive admission, which the idle
        // process holds shared; it asks that process to leave, upgrades, and attaches.
        [OneFileFact]
        public void Offline_upgrade_elsewhere_waits_for_the_idle_process()
        {
            Seed();
            var table = IdleTable();
            var readers = Filename + "-readers";
            Directory.CreateDirectory(readers);
            var requester = Requester();
            var result = requester.Do("shared");
            Report(result);
            result.Ok.Should().BeTrue(result.Line);
            result.Outcome.Should().Be("acquired");
            Directory.Exists(readers).Should().BeFalse("the upgrade retired the legacy remnant");
            table.Closed.Should().BeTrue();
            Closed(requester);
        }

        // X12: after a handoff the authority is Ready with no participant. The Direct opener writes,
        // grows the file and truncates the WAL; then a read-only and a writable Shared first opener
        // both see every Direct write, and fast reads resume.
        [OneFileFact]
        public void Ready_map_without_participants_after_a_handoff_serves_later_openers()
        {
            Seed();
            var table = IdleTable();
            var requester = Requester();
            requester.Do("direct").Ok.Should().BeTrue();
            table.Closed.Should().BeTrue();
            // The idle process could not retire the authority while the requester held DMS.
            AuthorityState().Should().Be((true, 0), "a handoff leaves a Ready map with no live slot");
            requester.Send("write:200").GetAwaiter().GetResult().Should().Be("write:200");
            requester.Send("close").GetAwaiter().GetResult().Should().Be("closed");
            using (var reader = new LiteDatabase(Connection(0, readOnly: true)))
            {
                Docs(reader).Should().Equal("1=saved", "700=direct");
                reader.GetCollection("bulk").Count().Should().Be(200);
            }
            using (var writer = new LiteDatabase(Connection(0)))
            {
                Docs(writer).Should().Equal("1=saved", "700=direct");
                writer.GetCollection("docs").Insert(Row(3));
                writer.GetCollection("bulk").Count().Should().Be(200);
                Engine(writer).MappedReaderTable.Reads.TryRead(out _).Should().BeTrue("fast reads resume after the writable open");
            }
            DocsNow().Should().Equal("1=saved", "3=saved", "700=direct");
        }
    }
}
#endif
