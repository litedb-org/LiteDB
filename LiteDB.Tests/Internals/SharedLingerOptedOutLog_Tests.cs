#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    /// <summary>
    /// Q2 (owner decision 2026-12-17): a connection that opted out of durable commits (DurableCommits = false)
    /// defers the idle checkpoint of a small WAL and may linger next to that WAL, which its tenure synced and
    /// published (Q1). The idle stamp then covers the WAL; an opener adopts the parked connection only while
    /// the files still match it, and the participant's drain completes the data file.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerOptedOutLog_Tests : SharedLingerExclusiveFixture
    {
        public SharedLingerOptedOutLog_Tests(ITestOutputHelper output) : base(output) { }

        private ConnectionString Requests(bool durable, int linger = Lingering, string password = null)
        {
            var connection = Connection(linger, password: password);
            connection.DurableCommits = durable;
            return connection;
        }

        // One write request: its idle stages, its connection and its participant.
        private (System.Collections.Generic.List<string> Stages, SharedEngine Engine, SharedMemoryReaderTable Table) Write(bool durable, int id, int payload = 0,
            string password = null)
        {
            SharedEngine engine = null;
            SharedMemoryReaderTable table = null;
            var stages = IdleStages(() =>
            {
                using var db = new LiteDatabase(Requests(durable, password: password));
                db.GetCollection("docs").Insert(Row(id, payload == 0 ? "saved" : new string('w', payload)));
                engine = Engine(db);
                table = engine.MappedReaderTable;
            });
            return (stages, engine, table);
        }

        private static void Quiet(SharedMemoryReaderTable table)
        {
            var map = table.Authority.Map;
            (map.Load(SharedMemoryLayout.Control + 8) & 1).Should().Be(0, "the tenure repaired and published its opted-out commits");
            map.Load(SharedMemoryLayout.RecoveryOwner).Should().Be(0);
            map.Load(SharedMemoryLayout.WriterOwner).Should().Be(0);
        }

        [OneFileTheory]
        [InlineData(false, null)]
        [InlineData(true, null)]
        [InlineData(false, "secret")]
        public void Opted_out_write_requests_linger_next_to_their_synced_WAL_and_are_adopted(bool durable, string password)
        {
            using (var seed = new LiteDatabase(Connection(0, password: password))) seed.GetCollection("docs").Insert(Row(1));
            SharedEngine previous = null;
            for (var i = 0; i < 4; i++)
            {
                var request = this.Write(durable, 10 + i, password: password);
                if (durable)
                {
                    // Unchanged: a durable last writable leaver completes the data file at Dispose.
                    request.Stages.Should().Contain("checkpointed");
                    LogEmpty.Should().BeTrue();
                }
                else
                {
                    request.Stages.Should().Equal(new[] { "skip:deferred" }, "a small WAL of opted-out commits waits for the drain");
                    LogEmpty.Should().BeFalse("the participant lingers next to its synced WAL");
                }
                request.Table.ParkedConnection.Should().BeSameAs(request.Engine);
                Quiet(request.Table);
                if (i > 0) request.Engine.Should().BeSameAs(previous, "the stamp matched: the opener adopted the parked connection");
                previous = request.Engine;
            }
            // The drain of the idle participant is the deferred step: the data file alone is complete.
            LiteDatabase.ReleaseIdle(Filename);
            // WAL truncation's one definition of empty: an emptied encrypted log keeps its preamble.
            new EngineSettings { Filename = Filename, Password = password }.SharedLogIsEmpty().Should().BeTrue();
            DataFileAlone(password).Should().BeEquivalentTo(new[] { "1=saved", "10=saved", "11=saved", "12=saved", "13=saved" });
        }

        [OneFileTheory]
        [InlineData("touched")]
        [InlineData("grown")]
        [InlineData("rewritten")]
        public void A_stale_WAL_stamp_is_never_adopted(string change)
        {
            Seed();
            var parked = this.Write(durable: false, 10);
            parked.Table.ParkedConnection.Should().BeSameAs(parked.Engine);
            LogEmpty.Should().BeFalse();
            var length = new FileInfo(Log).Length;
            if (change == "touched") File.SetLastWriteTimeUtc(Log, File.GetLastWriteTimeUtc(Log).AddSeconds(5));
            else if (change == "rewritten")
            {
                // Same length, same bytes, written in place (a copy tool or a restore of the same file): only the
                // times tell, and the stamp compares them.
                Thread.Sleep(20);
                using var log = new FileStream(Log, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                var page = new byte[Math.Min(length, LiteDB.Constants.PAGE_SIZE)];
                log.Position = length - page.Length;
                log.ReadExactly(page);
                log.Position = length - page.Length;
                log.Write(page);
                log.Flush(true);
            }
            else
                // A blank trailing slot is valid WAL content (a reclaimed slot), so recovery is unchanged.
                using (var log = new FileStream(Log, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                    log.SetLength(length + LiteDB.Constants.PAGE_SIZE);
            var next = this.Write(durable: false, 11);
            next.Engine.Should().NotBeSameAs(parked.Engine, "a WAL that differs from the stamp is never reused");
            parked.Engine.Disposed.Should().BeTrue("the participant that did not match was released with its parked connection");
            Quiet(next.Table);
            LiteDatabase.ReleaseIdle(Filename);
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().BeEquivalentTo(new[] { "1=saved", "10=saved", "11=saved" });
        }

        [OneFileFact]
        public void An_exclusive_requester_replays_the_synced_WAL_of_an_idle_writer()
        {
            Seed();
            var parked = this.Write(durable: false, 10);
            parked.Table.Idle.Should().BeTrue();
            LogEmpty.Should().BeFalse();
            var requester = Requester();
            var result = requester.Do("direct");
            Report(result);
            result.Ok.Should().BeTrue(result.Line);
            result.Outcome.Should().Be("acquired", "the idle process left on the request");
            result.Milliseconds.Should().BeLessThan(5000, "the idle process leaves within the request's bound");
            SpinWait.SpinUntil(() => parked.Table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
            parked.Engine.Disposed.Should().BeTrue("the parked connection left with its participant");
            // The requester holds bootstrap and DMS while it waits, so the drain leaves the synced WAL (design 3.5):
            // the requester opens the files itself, replays it, and its close completes the data file.
            Closed(requester);
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().BeEquivalentTo(new[] { "1=saved", "10=saved" });
        }

        // Review M5/F1: a coordinated mismatch whose content words never moved is foreign, WAL stamp or not. Here the
        // data file is rewritten in place while the files are probed, and another process holds the writer and
        // commits nothing while they are compared: the drain must neither open storage over the changed files nor
        // retire the authority, and the synced WAL stays exactly as the opted-out writer left it.
        [OneFileFact]
        public void A_foreign_change_next_to_a_writer_that_commits_nothing_never_opens_storage_over_the_WAL()
        {
            Seed();
            var parked = this.Write(durable: false, 10);
            parked.Table.Idle.Should().BeTrue();
            LogEmpty.Should().BeFalse();
            var wal = File.ReadAllBytes(Log);
            var data = File.ReadAllBytes(Filename);
            var peer = StartPeer(0);
            var final = new System.Collections.Generic.List<string>();
            bool? rewritten = null;
            var writing = false;
            SharedIdleStamp.IdleStampStage = (stage, _) =>
            {
                if (stage == "probing" && rewritten == null)
                {
                    try
                    {
                        // In place, same identity and bytes, a new write time: a copy tool touched the data file.
                        Thread.Sleep(20);
                        using var stream = new FileStream(Filename, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                        stream.Write(data, 0, data.Length);
                        stream.Flush(true);
                        rewritten = true;
                    }
                    catch (Exception error) when (WindowsFileRelease.IsWindows && (error is IOException || error is UnauthorizedAccessException))
                    {
                        rewritten = false;
                    }
                }
                // The probe has seen the difference. Now another process holds the writer and commits nothing.
                if (stage != "validate" || writing || rewritten != true) return;
                writing = true;
                peer.Do("open");
                peer.Do("begin");
            };
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                final.Add(stage);
                if (stage != "begin" || !writing) return;
                writing = false;
                peer.Do("rollback");
                peer.Do("close");
                peer.Exit();
            };
            try { LiteDatabase.ReleaseIdle(Filename); }
            finally
            {
                SharedIdleStamp.IdleStampStage = null;
                SharedMemoryFinalClose.FinalCloseStage = null;
            }
            parked.Table.Closed.Should().BeTrue();
            if (rewritten != true) return; // Windows refused the rewrite itself.
            final.Should().Contain("exclusive", "the drain was alone by the time it closed");
            final.Should().NotContain("write", "no content word moved: the difference is foreign and storage is never opened, WAL stamp or not");
            final.Should().NotContain("retired", "a foreign drain leaves the authority as it is");
            File.ReadAllBytes(Log).Should().Equal(wal, "the opted-out writer's synced WAL stays for the next opener");
            // The next opener replays it: nothing is lost.
            DocsNow().Should().BeEquivalentTo(new[] { "1=saved", "10=saved" });
        }

        [OneFileFact]
        public void A_peer_commit_ends_the_idle_state_and_the_drain_completes_the_data_file()
        {
            Seed();
            var parked = this.Write(durable: false, 10);
            parked.Table.Idle.Should().BeTrue();
            LogEmpty.Should().BeFalse();
            var peer = StartPeer(0);
            // The idle participant is held at its next evaluation while the peer commits and leaves. Unheld, a tick can
            // drain while the peer is still attached and the peer (shared linger=0, no sweep) closes at the same time:
            // both final closes see the other attached and the synced WAL waits for the next opener, the documented
            // lapse of two processes that leave together (docs/shared-one-file-linger.md, post-detach sweep).
            using (var hold = new SharedLingerTickHold(parked.Table))
            {
                peer.Do("open");
                peer.Do("write:50");
                peer.Do("close");
                peer.Exit();
                hold.Release();
                // The commit moved the content words: the idle participant leaves at its next tick, and its drain,
                // alone now, checkpoints both processes' commits.
                SpinWait.SpinUntil(() => parked.Table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
                hold.QueuedAt.Should().BeGreaterThanOrEqualTo(1, "the peer's commit ended the idle state at a tick");
            }
            parked.Engine.Disposed.Should().BeTrue();
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().BeEquivalentTo(new[] { "1=saved", "10=saved", "50=peer" });
        }

        [OneFileFact]
        public void A_killed_holder_of_a_synced_WAL_loses_no_commit()
        {
            Seed();
            var peer = StartPeer(Lingering, durable: false);
            peer.Do("open");
            peer.Do("write:60");
            peer.Do("close").Should().NotBe("closed:0", "the opted-out peer lingers next to its synced WAL");
            peer.Seen("idle").Should().Equal("skip:deferred");
            peer.Kill();
            // A cold opener recovers the WAL the killed process left: every commit is there.
            DocsNow().Should().BeEquivalentTo(new[] { "1=saved", "60=peer" });
            LogEmpty.Should().BeTrue("the last writable close completed the data file");
            DataFileAlone().Should().BeEquivalentTo(new[] { "1=saved", "60=peer" });
        }

        [OneFileFact]
        public void A_durable_opener_does_not_adopt_it_and_completes_the_data_file_it_finds()
        {
            Seed();
            var parked = this.Write(durable: false, 10);
            LogEmpty.Should().BeFalse();
            var durable = this.Write(durable: true, 20);
            durable.Engine.Should().NotBeSameAs(parked.Engine, "DurableCommits is part of the settings fingerprint");
            durable.Stages.Should().Contain("checkpointed", "a durable last writable leaver completes the data file at Dispose");
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().BeEquivalentTo(new[] { "1=saved", "10=saved", "20=saved" });
        }

        [OneFileFact]
        public void A_request_that_committed_nothing_completes_the_WAL_it_finds()
        {
            Seed();
            // Another process's opted-out commit lingers next to its synced WAL.
            var peer = StartPeer(Lingering, durable: false);
            peer.Do("open");
            peer.Do("write:60");
            peer.Do("close").Should().NotBe("closed:0");
            // This process's opted-out request only reads: its participant made no opted-out commit, so the WAL it
            // finds is not its own to defer; as the last writable leaver next to an idle peer it completes the data file.
            var stages = IdleStages(() =>
            {
                using var db = new LiteDatabase(Requests(durable: false));
                Docs(db).Should().BeEquivalentTo(new[] { "1=saved", "60=peer" });
            });
            stages.Should().Contain("checkpointed").And.NotContain("skip:deferred",
                "only the participant's own opted-out commits defer the idle checkpoint");
            DataFileAlone().Should().BeEquivalentTo(new[] { "1=saved", "60=peer" });
            peer.Exit();
        }

        [OneFileFact]
        public void A_WAL_at_the_close_threshold_is_checkpointed_at_Dispose()
        {
            Seed();
            // One request whose own commit passes CLOSE_CHECKPOINT_PAGES: deferring would leave a large WAL to replay.
            var request = this.Write(durable: false, 10, payload: (SharedEngine.CLOSE_CHECKPOINT_PAGES + 4) * LiteDB.Constants.PAGE_SIZE);
            request.Stages.Should().Contain("checkpointed").And.NotContain("skip:deferred");
            LogEmpty.Should().BeTrue();
            request.Table.ParkedConnection.Should().BeSameAs(request.Engine);
            DataFileAlone().Should().HaveCount(2);
        }
    }
}
#endif
