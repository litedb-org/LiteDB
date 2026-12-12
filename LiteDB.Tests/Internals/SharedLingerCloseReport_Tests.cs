#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// What a close with Shared linger on reports when it leaves WAL content (review F-A, F-D):
    /// one event at the end of the close, IdleCheckpointFailed for an exception and
    /// IdleCheckpointSkipped with a reason otherwise. A read-only participant never writes the
    /// database files; when it leaves last, the lapse is reported and nothing is written.
    /// The other reasons are asserted where their schedules already are: peer-attached (K4),
    /// no-tenure-not-alone (K7), sweep-timeout (K12, K15), sweep-owned-by-other (sweep tests).
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerCloseReport_Tests : SharedLingerDutyFixture
    {
        private void Seed()
        {
            using var seed = new LiteDatabase(Connection(0));
            seed.GetCollection("docs").Insert(Row(1));
        }

        /// <summary>A sibling wrote and is gone; <paramref name="last"/> never held the writer tenure.</summary>
        private LiteDatabase LastWithoutTenure(out SharedMemoryReaderTable table)
        {
            var last = new LiteDatabase(Connection(Lingering));
            using (var writer = new LiteDatabase(Connection(Lingering))) writer.GetCollection("docs").Insert(Row(2));
            table = Engine(last).MappedReaderTable;
            LogEmpty.Should().BeFalse();
            return last;
        }

        // F-A, scenario 1: a writer commits next to an attached read-only process, which leaves last.
        [OneFileTheory]
        [InlineData(Lingering)]
        [InlineData(0)]
        public void Read_only_process_that_leaves_last_writes_nothing_and_reports_the_lapse(int linger)
        {
            Seed();
            var events = Listen();
            var final = new List<string>();
            SharedMemoryReaderTable table;
            string before;
            List<string> sweeps = null;
            using (var db = new LiteDatabase(Connection(linger, readOnly: true)))
            {
                table = Engine(db).MappedReaderTable;
                Docs(db).Should().Equal("1=saved");
                var writer = StartPeer(Lingering);
                writer.Do("open");
                writer.Do("write:2");
                writer.Do("close").Should().NotBe("closed:0", "the writer cannot truncate next to us");
                writer.Exit();
                Docs(db).Should().Equal("1=saved", "2=peer");
                before = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(TempFile.ReadAllBytesShared(Filename)));
                SharedMemoryFinalClose.FinalCloseStage = stage => final.Add(stage);
                sweeps = SweepStages(() => db.Dispose());
            }
            SharedMemoryFinalClose.FinalCloseStage = null;
            table.Closed.Should().BeTrue("a participant next to WAL content never lingers");
            // Read-only is read-only: no core, no checkpoint, no sweep, the data file untouched.
            final.Should().Contain("exclusive", "it was the last to leave").And.NotContain("write");
            sweeps.Should().BeEmpty();
            LogEmpty.Should().BeFalse();
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(TempFile.ReadAllBytesShared(Filename))).Should().Be(before);
            // With linger on the lapse is said; with linger off nothing new runs (phase 3).
            events.Skips(Filename).Should().Equal(linger == 0 ? Array.Empty<string>() : new[] { SharedIdleSkip.ReadOnlyLastLeaver });
            events.For(Filename).Should().BeEmpty();
            // What completes the file: the next writable open and close.
            using (var next = new LiteDatabase(Connection(0))) Docs(next).Should().Equal("1=saved", "2=peer");
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().Equal("1=saved", "2=peer");
        }

        // F-A, scenario 2: the read-only process is idle and lingering when the writer commits.
        // From S3b the moved content words alone start the drain at the next tick; the tick is held
        // until the writer has left, and the drain is started by that tick or by ReleaseIdle.
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Idle_read_only_participant_that_drains_last_writes_nothing_and_reports_the_lapse(bool byTick)
        {
            Seed();
            var events = Listen();
            SharedMemoryReaderTable table;
            using (var db = new LiteDatabase(Connection(Lingering, readOnly: true)))
            {
                table = Engine(db).MappedReaderTable;
                Docs(db).Should().Equal("1=saved");
            }
            table.Idle.Should().BeTrue();
            var final = new List<string>();
            List<string> sweeps;
            using (var tick = new SharedLingerTickHold(table))
            {
                var writer = StartPeer(Lingering);
                writer.Do("open");
                writer.Do("write:2");
                writer.Do("close").Should().NotBe("closed:0");
                writer.Exit();
                table.Idle.Should().BeTrue();
                SharedMemoryFinalClose.FinalCloseStage = stage => { lock (final) final.Add(stage); };
                sweeps = SweepStages(() =>
                {
                    if (!byTick) LiteDatabase.ReleaseIdle(Filename);
                    else
                    {
                        tick.Release();
                        SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue("the content words moved");
                        tick.QueuedAt.Should().Be(1);
                    }
                });
            }
            SharedMemoryFinalClose.FinalCloseStage = null;
            table.Closed.Should().BeTrue();
            final.Should().Contain("exclusive").And.NotContain("write");
            sweeps.Should().BeEmpty();
            LogEmpty.Should().BeFalse("the WAL waits for the next writable open, not for an interval");
            events.Skips(Filename).Should().Equal(SharedIdleSkip.ReadOnlyLastLeaver);
            using (var next = new LiteDatabase(Connection(0))) Docs(next).Should().Equal("1=saved", "2=peer");
            LogEmpty.Should().BeTrue();
        }

        // F-A, the writer's side: its Dispose says who has the duty, also when that process cannot do it.
        [OneFileFact]
        public void Writer_next_to_a_read_only_process_reports_peer_attached()
        {
            Seed();
            var events = Listen();
            var reader = StartPeer(Lingering);
            reader.Do("open:ro");
            reader.Do("read").Should().Be("read:1");
            IdleStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering));
                db.GetCollection("docs").Insert(Row(2));
            }).Should().Equal("skip:peer");
            events.Skips(Filename).Should().Equal(SharedIdleSkip.PeerAttached);
            LogEmpty.Should().BeFalse();
            // The read-only process leaves last and leaves the WAL.
            reader.Do("close").Should().NotBe("closed:0");
            reader.Exit();
            DataFileAlone().Should().Equal("1=saved");
            using (var next = new LiteDatabase(Connection(0))) Docs(next).Should().Equal("1=saved", "2=saved");
        }

        // A read-only process that is not the last to leave reports nothing: someone else is attached.
        [OneFileFact]
        public void Read_only_process_that_is_not_the_last_reports_nothing()
        {
            Seed();
            var events = Listen();
            var writer = StartPeer(Lingering);
            writer.Do("open");
            writer.Do("write:2");
            using (var db = new LiteDatabase(Connection(Lingering, readOnly: true))) Docs(db).Should().Equal("1=saved", "2=peer");
            events.Skips(Filename).Should().BeEmpty();
            writer.Do("close").Should().Be("closed:0");
            writer.Exit();
        }

        [OneFileFact]
        public void Reentrant_dispose_next_to_another_process_reports_reentrant()
        {
            Seed();
            var events = Listen();
            var peer = StartPeer(0);
            peer.Do("open");
            peer.Do("read");
            LiteDatabase db = null;
            IEnumerable<BsonDocument> Rows()
            {
                yield return Row(3);
                db.Dispose();
            }
            SharedMemoryReaderTable table = null;
            var stages = IdleStages(() =>
            {
                db = new LiteDatabase(Connection(Lingering));
                table = Engine(db).MappedReaderTable;
                db.GetCollection("docs").Insert(Row(2));
                try { db.GetCollection("docs").InsertBulk(Rows()); }
                catch (Exception) { /* The outer call's fate is the one it has without linger. */ }
            });
            stages.Should().Equal("skip:reentrant");
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
            events.Skips(Filename).Should().Equal(SharedIdleSkip.Reentrant);
            peer.Do("close");
            peer.Exit();
        }

        // The final close itself finds CHECKPOINT = 0: no tenure, so the idle step never read the pragma.
        [OneFileFact]
        public void Final_close_with_checkpoint_pragma_zero_reports_checkpoint_disabled()
        {
            using (var seed = new LiteDatabase(Connection(0)))
            {
                seed.GetCollection("docs").Insert(Row(1));
                seed.CheckpointSize = 0;
            }
            var events = Listen();
            var last = LastWithoutTenure(out var table);
            IdleStages(() => last.Dispose()).Should().Equal("due", "skip:no-tenure");
            table.Closed.Should().BeTrue();
            LogEmpty.Should().BeFalse();
            events.Skips(Filename).Should().Equal(SharedIdleSkip.CheckpointDisabled);
        }

        // The three places where a final close that is alone declines.
        [OneFileFact]
        public void Final_close_that_cannot_take_the_main_mutex_reports_declined()
        {
            Seed();
            var events = Listen();
            var last = LastWithoutTenure(out var table);
            using var holding = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                using var main = SharedMutexFactory.Create(SharedMutexNameFactory.Create(table.Settings.Filename, table.Settings.SharedMutexNameStrategy));
                main.WaitOne();
                holding.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                main.ReleaseMutex();
            });
            holder.Start();
            try
            {
                holding.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                var final = new List<string>();
                SharedMemoryFinalClose.FinalCloseStage = stage => final.Add(stage);
                last.Dispose();
                SharedMemoryFinalClose.FinalCloseStage = null;
                final.Should().Contain("exclusive").And.NotContain("main");
            }
            finally
            {
                release.Set();
                holder.Join();
            }
            LogEmpty.Should().BeFalse();
            events.Skips(Filename).Should().Equal(SharedIdleSkip.FinalCloseDeclined);
            events.For(Filename).Should().BeEmpty();
            using (var next = new LiteDatabase(Connection(0))) Docs(next).Should().Equal("1=saved", "2=saved");
        }

        [OneFileFact]
        public void Final_close_that_finds_another_file_at_the_path_reports_declined()
        {
            Seed();
            var other = Path.Combine(_directory, "other.db");
            using (var foreign = new LiteDatabase(other)) foreign.GetCollection("docs").Insert(Row(9, "foreign"));
            var replacement = File.ReadAllBytes(other);
            var events = Listen();
            var last = LastWithoutTenure(out var table);
            try { File.Move(other, Filename, overwrite: true); }
            catch (Exception error) when (WindowsFileRelease.IsWindows && (error is IOException || error is UnauthorizedAccessException))
            {
                last.Dispose();
                return; // Windows refused the replacement; nothing to assert.
            }
            var final = new List<string>();
            SharedMemoryFinalClose.FinalCloseStage = stage => final.Add(stage);
            last.Dispose();
            SharedMemoryFinalClose.FinalCloseStage = null;
            final.Should().Contain("main").And.NotContain("write");
            File.ReadAllBytes(Filename).Should().Equal(replacement);
            events.Skips(Filename).Should().Equal(SharedIdleSkip.FinalCloseDeclined);
        }

        // Never silent: whatever the final close believes, content that is in the WAL when a
        // writable last leaver is done is reported.
        [OneFileFact]
        public void Final_close_that_ends_with_content_in_the_wal_is_never_silent()
        {
            Seed();
            var events = Listen();
            var last = LastWithoutTenure(out var table);
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                if (stage == "checkpointed") File.WriteAllBytes(Log, new byte[8192]);
            };
            last.Dispose();
            SharedMemoryFinalClose.FinalCloseStage = null;
            table.Closed.Should().BeTrue();
            LogEmpty.Should().BeFalse();
            events.Skips(Filename).Should().Equal(SharedIdleSkip.FinalCloseDeclined);
        }

        // An error that ends the final close is a failure, whether it is thrown or returned by the core's close.
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Final_close_error_is_reported_as_a_failure_and_never_thrown(bool insideCheckpoint)
        {
            Seed();
            var events = Listen();
            var last = LastWithoutTenure(out var table);
            var opened = false;
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                if (stage == "opened") opened = true;
                if (!insideCheckpoint && stage == "write") throw new IOException("injected final close failure");
            };
            EngineState.SimulateProcessCrash = stage =>
            {
                if (insideCheckpoint && opened && stage == "checkpoint-after-page-write") throw new IOException("injected final close failure");
            };
            Action dispose = () => last.Dispose();
            dispose.Should().NotThrow();
            SharedMemoryFinalClose.FinalCloseStage = null;
            EngineState.SimulateProcessCrash = null;
            table.Closed.Should().BeTrue();
            LogEmpty.Should().BeFalse();
            var raised = events.For(Filename).Should().ContainSingle().Subject;
            raised.Type.Should().Be(typeof(IOException).FullName);
            raised.Message.Should().Contain("injected final close failure");
            events.Skips(Filename).Should().BeEmpty("one event per close");
            events.OnlyKnownEvents();
            for (var repeat = 0; repeat < 2; repeat++)
            {
                using var next = new LiteDatabase(Filename);
                Docs(next).Should().Equal("1=saved", "2=saved");
            }
        }

        // The decision of one Dispose is not the reason of a later close.
        [OneFileFact]
        public void Decision_of_an_earlier_dispose_is_not_reported_by_a_later_close()
        {
            Seed();
            var events = Listen();
            var peer = StartPeer(0);
            peer.Do("open");
            peer.Do("read");
            LiteDatabase second = null;
            IBsonDataReader result = null;
            SharedMemoryReaderTable table = null;
            // The first connection is the last one when it is disposed, next to the peer: "peer-attached"
            // is recorded. Before it closes anything, a second connection joins the participant.
            IdleStages(() =>
            {
                var first = new LiteDatabase(Connection(Lingering));
                table = Engine(first).MappedReaderTable;
                first.GetCollection("docs").InsertBulk(Enumerable.Range(2, 150).Select(id => Row(id)));
                first.Dispose();
            }, stage => { if (stage == "skip:peer") second = new LiteDatabase(Connection(Lingering)); }).Should().Equal("skip:peer");
            Engine(second).MappedReaderTable.Should().BeSameAs(table);
            table.Closed.Should().BeFalse();
            events.Skips(Filename).Should().BeEmpty("nothing closed yet");
            // The second connection leaves with a result open: no checkpoint is due at its Dispose,
            // and the participant closes when the result does, still next to the peer.
            result = second.Execute("SELECT $ FROM docs");
            result.Read().Should().BeTrue();
            IdleStages(() => second.Dispose()).Should().Equal("skip:not-due");
            result.Dispose();
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
            events.Skips(Filename).Should().Equal(SharedIdleSkip.SweepOwnedByOther);
            peer.Do("close").Should().Be("closed:0");
            peer.Exit();
        }

        // Nothing to report when the close leaves no WAL content, whatever the idle step decided.
        [OneFileFact]
        public void Close_that_completes_the_file_reports_nothing()
        {
            Seed();
            var events = Listen();
            var last = LastWithoutTenure(out var table);
            IdleStages(() => last.Dispose()).Should().Equal("due", "skip:no-tenure");
            table.Closed.Should().BeTrue();
            LogEmpty.Should().BeTrue();
            using (var db = new LiteDatabase(Connection(Lingering))) db.GetCollection("docs").Insert(Row(3));
            events.Skips(Filename).Should().BeEmpty();
            events.For(Filename).Should().BeEmpty();
        }
    }
}
#endif
