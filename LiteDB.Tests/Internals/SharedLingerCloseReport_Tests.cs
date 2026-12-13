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

        /// <summary>
        /// Rows for a result that streams instead of being buffered (more than 100 values), so the
        /// open result holds a reader lease; see the harness command "lease".
        /// </summary>
        private void SeedLeasable()
        {
            using var seed = new LiteDatabase(Connection(0));
            seed.GetCollection("bulk").InsertBulk(Enumerable.Range(1, 150).Select(id => Row(id, "bulk")));
        }

        private static IBsonDataReader Lease(LiteDatabase db)
        {
            var result = db.Execute("SELECT $ FROM bulk");
            result.Read().Should().BeTrue();
            return result;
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

        // The last connection's idle step cannot get main within its bound (held elsewhere until then):
        // it leaves the WAL to the final close, whose outcome these tests are about.
        private List<string> DisposeWithoutTenure(LiteDatabase last) => IdleStagesWithReacquireRefused(() => last.Dispose());

        // F-A, scenario 1: a writer commits next to an attached read-only process, which leaves last.
        // From S3b (orchestrator decision after the phase 3 integration review) the writer is the last
        // writable leaver: its Dispose completes the data file next to us, up to the oldest version
        // a reader lease of ours still holds. The writer keeps its tenure until Dispose by phase 3's
        // policy: an attached process that asks for nothing is not tenure pressure.
        [OneFileTheory]
        [InlineData(Lingering, false)]
        [InlineData(0, false)]
        [InlineData(Lingering, true)]
        [InlineData(0, true)]
        public void Read_only_process_that_leaves_last_writes_nothing_and_reports_the_lapse(int linger, bool lease)
        {
            Seed();
            SeedLeasable();
            var events = Listen();
            var final = new List<string>();
            SharedMemoryReaderTable table;
            string before;
            List<string> sweeps = null;
            using (var db = new LiteDatabase(Connection(linger, readOnly: true)))
            {
                table = Engine(db).MappedReaderTable;
                Docs(db).Should().Equal("1=saved");
                var held = lease ? Lease(db) : null;
                var writer = StartPeer(Lingering);
                writer.Do("open");
                writer.Do("write:2");
                writer.Do("close");
                writer.Seen("idle").Should().Equal(new[] { "due", "entered", "checkpointed" }, "a read-only process in use does not stop the step");
                writer.Exit();
                // The contract of the last writable leaver; a lease of ours bounds what it could backfill.
                DataFileAlone().Should().Equal(lease ? new[] { "1=saved" } : new[] { "1=saved", "2=peer" });
                held?.Dispose();
                Docs(db).Should().Equal("1=saved", "2=peer");
                before = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(TempFile.ReadAllBytesShared(Filename)));
                SharedMemoryFinalClose.FinalCloseStage = stage => { lock (final) final.Add(stage); };
                sweeps = SweepStages(() => db.Dispose());
                // A lease always leaves content. Without one the writer emptied the WAL next to us
                // (WAL truncation next to attached processes), so with linger on this participant is
                // clean and lingers; it closes when released, as the last to leave.
                LogEmpty.Should().Be(!lease);
                if (linger > 0 && !lease)
                {
                    table.Idle.Should().BeTrue("a clean participant lingers");
                    final.Should().BeEmpty();
                    sweeps.AddRange(SweepStages(() => LiteDatabase.ReleaseIdle(Filename)));
                }
            }
            SharedMemoryFinalClose.FinalCloseStage = null;
            table.Closed.Should().BeTrue(lease ? "a participant next to WAL content never lingers" : "it closed or was released");
            // Read-only is read-only: no core, no checkpoint, no sweep, the data file untouched.
            final.Should().Contain("exclusive", "it was the last to leave").And.NotContain("write");
            sweeps.Should().BeEmpty();
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(TempFile.ReadAllBytesShared(Filename))).Should().Be(before);
            // WAL content left behind is said with linger on; with linger off nothing new runs (phase 3).
            LogEmpty.Should().Be(!lease);
            events.Skips(Filename).Should().Equal(linger == 0 || !lease ? Array.Empty<string>() : new[] { SharedIdleSkip.ReadOnlyLastLeaver });
            events.For(Filename).Should().BeEmpty();
            // What completes the file: the next writable open and close.
            using (var next = new LiteDatabase(Connection(0))) Docs(next).Should().Equal("1=saved", "2=peer");
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().Equal("1=saved", "2=peer");
        }

        // F-A, scenario 2: the read-only process is idle and lingering when the writer commits.
        // From S3b the moved content words alone start the drain at the next tick; the tick is held
        // until the writer has left, and the drain is started by that tick or by ReleaseIdle. The
        // writer, the last writable leaver, completes the data file next to the idle process (it
        // keeps its tenure until Dispose by phase 3's policy).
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
                writer.Do("close");
                writer.Exit();
                DataFileAlone().Should().Equal(new[] { "1=saved", "2=peer" }, "the writer's Dispose returned");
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
            // The idle process holds no reader lease, so the writer emptied the WAL next to it (WAL
            // truncation next to attached processes): nothing is left, and nothing is said.
            LogEmpty.Should().BeTrue();
            events.Skips(Filename).Should().BeEmpty();
            DataFileAlone().Should().Equal("1=saved", "2=peer");
            using (var next = new LiteDatabase(Connection(0))) Docs(next).Should().Equal("1=saved", "2=peer");
            LogEmpty.Should().BeTrue();
        }

        // F-A, the writer's side (orchestrator decision after the phase 3 integration review): a
        // read-only process never writes, so a writer that disposes next to one is the last writable
        // leaver, and the data file alone holds every commit when its Dispose returns, up to the
        // oldest version a reader lease of that process still holds. This process keeps its writer
        // tenure until Dispose by phase 3's policy: an attached process that asks for nothing is
        // not tenure pressure.
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Writer_next_to_a_read_only_process_completes_the_data_file(bool lease)
        {
            Seed();
            SeedLeasable();
            var events = Listen();
            var reader = StartPeer(Lingering);
            reader.Do("open:ro");
            reader.Do("read").Should().Be("read:1");
            if (lease) reader.Do("lease");
            IdleStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering));
                db.GetCollection("docs").InsertBulk(Enumerable.Range(2, 5).Select(id => Row(id)));
            }).Should().Equal("due", "entered", "checkpointed");
            var all = new[] { "1=saved", "2=saved", "3=saved", "4=saved", "5=saved", "6=saved" };
            DataFileAlone().Should().Equal(lease ? new[] { "1=saved" } : all,
                lease ? "the lease holds the version before these commits" : "nothing holds an older version");
            events.For(Filename).Should().BeEmpty();
            if (lease)
            {
                LogEmpty.Should().BeFalse("the leased version still needs the WAL");
                reader.Do("unlease");
            }
            // The read-only process leaves last and writes nothing; the next writable open and close
            // completes whatever a lease kept in the WAL.
            reader.Do("close");
            reader.Exit();
            DataFileAlone().Should().Equal(lease ? new[] { "1=saved" } : all);
            using (var next = new LiteDatabase(Connection(0))) Docs(next).Should().Equal(all);
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().Equal(all);
        }

        // A participant opened read-only says so until a writable connection of it takes the writer:
        // from then on that process may write, and a writer elsewhere is not the last writable leaver.
        [OneFileFact]
        public void Read_only_participant_joined_by_a_writer_counts_as_a_writer()
        {
            Seed();
            // The default protocol (no SharedOneFile override): read-only and writable connections share one participant.
            ConnectionString Default(bool readOnly) => new ConnectionString
                { Filename = Filename, Connection = ConnectionType.Shared, SharedLinger = Lingering, ReadOnly = readOnly };
            using var reader = new LiteDatabase(Default(readOnly: true));
            Docs(reader).Should().Equal("1=saved");
            var table = Engine(reader).MappedReaderTable;
            long Word() => table.Authority.Map.Load(table.Authority.Block + SharedMemoryLayout.ReadOnlyAccess);
            Word().Should().Be(1);
            table.Should().NotBeNull("the default protocol selects the mapped participant here");
            // Phase 3 lets a writable connection join a participant opened read-only (W1-14-1).
            using var writer = new LiteDatabase(Default(readOnly: false));
            Engine(writer).MappedReaderTable.Should().BeSameAs(table, "a writable connection joins the participant");
            Word().Should().Be(1, "joining alone does not write");
            writer.GetCollection("docs").Insert(Row(3));
            Word().Should().Be(0, "its writer tenure was requested");
            var peer = StartPeer(Lingering);
            peer.Do("open");
            peer.Do("write:2");
            peer.Do("close");
            peer.Seen("idle").Should().Equal(new[] { "skip:peer" }, "this process may still write");
            peer.Exit();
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

        // The final close itself finds CHECKPOINT = 0: no tenure (its reacquisition timed out), so the idle
        // step never read the pragma.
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
            DisposeWithoutTenure(last).Should().Equal("due", "reacquire", "reacquire-timeout", "skip:no-tenure");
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
            DisposeWithoutTenure(last).Should().Equal("due", "reacquire", "reacquire-timeout", "skip:no-tenure");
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
            DisposeWithoutTenure(last).Should().Equal("due", "reacquire", "reacquire-timeout", "skip:no-tenure");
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
            Action dispose = () => DisposeWithoutTenure(last).Should().Equal("due", "reacquire", "reacquire-timeout", "skip:no-tenure");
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
            // The true reason (review r-linger-onp5-round2): the last writable connection left with a result
            // open, so the step was never attempted; not "it ran but could not truncate".
            events.Skips(Filename).Should().Equal(SharedIdleSkip.NotAttempted);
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
            DisposeWithoutTenure(last).Should().Equal("due", "reacquire", "reacquire-timeout", "skip:no-tenure");
            table.Closed.Should().BeTrue();
            LogEmpty.Should().BeTrue();
            using (var db = new LiteDatabase(Connection(Lingering))) db.GetCollection("docs").Insert(Row(3));
            events.Skips(Filename).Should().BeEmpty();
            events.For(Filename).Should().BeEmpty();
        }
    }
}
#endif
