#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    /// <summary>
    /// The idle checkpoint (design v2.1 section 3.2, tests K1 to K12): the last connection of a
    /// process completes the data file inside the writer tenure it already holds, or attempts
    /// nothing. Dispose never throws because of it and never waits for anyone.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerIdleCheckpoint_Tests : SharedLingerDutyFixture
    {
        // K1, K9. Failing-first on S1: a write request did not linger.
        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public void Write_request_leaves_a_complete_data_file_and_lingers(string password)
        {
            using (var seed = new LiteDatabase(Connection(0, password: password))) seed.GetCollection("docs").Insert(Row(1));
            var second = TempFile.ReadAllBytesShared(Filename).Skip(8192).Take(8192).ToArray();
            SharedMemoryReaderTable table = null;
            var stages = IdleStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering, password: password));
                table = Engine(db).MappedReaderTable;
                db.GetCollection("docs").Insert(Row(2));
                db.GetCollection("docs").EnsureIndex("value");
                // A read after the writes: its cached engine predates the truncation and must not be trusted after it.
                Docs(db).Should().Equal("1=saved", "2=saved");
                LogEmpty.Should().BeFalse("the commits are in the WAL while the connection is open");
            });
            LogEmpty.Should().BeTrue("the idle checkpoint truncated the WAL; the tenure's close removes the empty file");
            table.Idle.Should().BeTrue("a write request lingers once its commits are in the data file");
            DataFileAlone(password).Should().Equal("1=saved", "2=saved");
            stages.Should().Equal("due", "entered", "checkpointed");
            // The truncation rotated the WAL salt in the header page: physical page 0 of a plain
            // file, physical page 1 of an encrypted one (K9).
            if (password != null)
                TempFile.ReadAllBytesShared(Filename).Skip(8192).Take(8192).Should().NotEqual(second);
            using (var again = new LiteDatabase(Connection(Lingering, password: password)))
            {
                Engine(again).MappedReaderTable.Should().BeSameAs(table, "the stamp taken after the checkpoint still matches");
                Docs(again).Should().Equal("1=saved", "2=saved");
                again.GetCollection("docs").Count(Query.EQ("value", "saved")).Should().Be(2);
                again.GetCollection("docs").Insert(Row(3));
                Docs(again).Should().Equal("1=saved", "2=saved", "3=saved");
            }
            DataFileAlone(password).Should().Equal("1=saved", "2=saved", "3=saved");
        }

        [OneFileFact]
        public void Every_write_request_ends_complete_and_a_read_request_costs_nothing()
        {
            for (var request = 1; request <= 3; request++)
            {
                var stages = IdleStages(() =>
                {
                    using var db = new LiteDatabase(Connection(Lingering));
                    db.GetCollection("docs").Insert(Row(request));
                });
                stages.Should().Equal("due", "entered", "checkpointed");
                LogEmpty.Should().BeTrue();
                DataFileAlone().Should().HaveCount(request);
            }
            // A request that committed nothing finds the WAL empty: the step stops at its first file check.
            IdleStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering));
                Docs(db).Should().HaveCount(3);
            }).Should().Equal("skip:log-empty");
        }

        // K2: an I/O failure before anything reached the data file, after partial progress, and
        // after the salt rotation; and any other exception type.
        [OneFileTheory]
        [InlineData("checkpoint-before-page-write", typeof(IOException))]
        [InlineData("checkpoint-after-page-write", typeof(IOException))]
        [InlineData("checkpoint-before-clear", typeof(IOException))]
        [InlineData("checkpoint-after-page-write", typeof(InvalidOperationException))]
        public void Failed_idle_checkpoint_is_reported_and_never_thrown(string cut, Type type)
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var events = Listen();
            SharedMemoryReaderTable table = null;
            var armed = false;
            var reached = 0;
            EngineState.SimulateProcessCrash = stage =>
            {
                if (!armed || stage != cut) return;
                reached++;
                throw (Exception)Activator.CreateInstance(type, "injected idle checkpoint failure");
            };
            var stages = IdleStages(() =>
            {
                var db = new LiteDatabase(Connection(Lingering));
                table = Engine(db).MappedReaderTable;
                db.GetCollection("docs").Insert(Row(2));
                db.GetCollection("docs").EnsureIndex("value");
                Action dispose = () => db.Dispose();
                dispose.Should().NotThrow("Dispose never throws because of the idle checkpoint (Q5)");
            }, stage => armed = stage == "entered");
            EngineState.SimulateProcessCrash = null;
            reached.Should().Be(1);
            stages.Should().Equal("due", "entered", "failed");
            // The engine reports an I/O failure as such and anything else as a LiteException; both carry the cause.
            var raised = events.For(Filename).Should().ContainSingle().Subject;
            raised.Name.Should().Be("IdleCheckpointFailed");
            raised.Type.Should().Be(type == typeof(IOException) ? typeof(IOException).FullName : typeof(LiteException).FullName);
            raised.Message.Should().Contain("injected idle checkpoint failure");
            events.Skips(Filename).Should().BeEmpty("a failure is one event; the declined close after it is not reported again");
            LogEmpty.Should().BeFalse("a non-empty WAL after the last Dispose is the signal");
            table.Idle.Should().BeFalse();
            table.Closed.Should().BeTrue("a participant whose checkpoint failed never lingers");
            for (var repeat = 0; repeat < 2; repeat++)
            {
                using var db = new LiteDatabase(Filename);
                Docs(db).Should().Equal("1=saved", "2=saved");
                Assert.NotNull(db.GetCollection("docs").FindOne(Query.EQ("value", "saved")));
            }
            LogEmpty.Should().BeTrue("the next opener recovered and truncated");
        }

        [OneFileFact]
        public void Failure_outside_the_checkpoint_is_caught_and_the_close_is_the_ordinary_one()
        {
            var events = Listen();
            SharedMemoryReaderTable table = null;
            IdleStages(() =>
            {
                var db = new LiteDatabase(Connection(Lingering));
                table = Engine(db).MappedReaderTable;
                db.GetCollection("docs").Insert(Row(1));
                Action dispose = () => db.Dispose();
                dispose.Should().NotThrow();
            }, stage => { if (stage == "entered") throw new NotSupportedException("injected step failure"); });
            events.For(Filename).Should().Equal(("IdleCheckpointFailed", typeof(NotSupportedException).FullName, "injected step failure"));
            // Nothing was checkpointed, so the participant is not clean: the synchronous final close runs.
            table.Closed.Should().BeTrue();
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().Equal("1=saved");
        }

        // K3.
        [OneFileTheory]
        [InlineData(Lingering)]
        [InlineData(0)]
        public void Checkpoint_pragma_zero_disables_the_idle_checkpoint_as_it_disables_close_checkpoints(int linger)
        {
            var events = Listen();
            SharedMemoryReaderTable table = null;
            var stages = IdleStages(() =>
            {
                using var db = new LiteDatabase(Connection(linger));
                table = Engine(db).MappedReaderTable;
                db.CheckpointSize = 0;
                db.GetCollection("docs").Insert(Row(1));
            });
            if (linger == 0) stages.Should().BeEmpty();
            else stages.Should().Equal("due", "entered", "skip:disabled");
            // The same observable result with and without linger: nothing lingers, the WAL keeps the commits.
            table.Closed.Should().BeTrue();
            LogEmpty.Should().BeFalse();
            // The lapse is the user's choice; with linger on it is still said, without it nothing is.
            events.Skips(Filename).Should().Equal(linger == 0 ? Array.Empty<string>() : new[] { SharedIdleSkip.CheckpointDisabled });
            events.For(Filename).Should().BeEmpty();
            using var cold = new LiteDatabase(Filename);
            Docs(cold).Should().Equal("1=saved");
        }

        // K4.
        [OneFileFact]
        public void Live_peer_process_means_no_checkpoint_is_attempted_and_nothing_lingers()
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var peer = StartPeer(0);
            peer.Do("open");
            peer.Do("read").Should().Be("read:1");
            var events = Listen();
            SharedMemoryReaderTable table = null;
            var elapsed = new Stopwatch();
            var final = new List<string>();
            List<string> sweeps = null;
            SharedMemoryFinalClose.FinalCloseStage = stage => final.Add(stage);
            var stages = IdleStages(() => sweeps = SweepStages(() =>
            {
                var db = new LiteDatabase(Connection(Lingering));
                table = Engine(db).MappedReaderTable;
                db.GetCollection("docs").Insert(Row(2));
                elapsed.Start();
                db.Dispose();
                elapsed.Stop();
            }));
            SharedMemoryFinalClose.FinalCloseStage = null;
            stages.Should().Equal("skip:peer");
            WaitedForNobody(final, sweeps, elapsed.Elapsed);
            table.Closed.Should().BeTrue("the participant is not clean, so it does not linger");
            LogEmpty.Should().BeFalse("nobody can truncate next to an attached process");
            events.Skips(Filename).Should().Equal(SharedIdleSkip.PeerAttached);
            events.OnlyKnownEvents();
            // The duty is the peer's when it leaves.
            peer.Do("read").Should().Be("read:2");
            peer.Do("close").Should().Be("closed:0");
            peer.Exit();
            DataFileAlone().Should().Equal("1=saved", "2=saved");
        }

        /// <summary>
        /// Dispose next to a live process entered nothing that can wait for it: the final close
        /// never became exclusive (so it never waited for the main mutex), and its sweep got the
        /// bootstrap mutex and stopped at the attached process. The time bound is a backstop only.
        /// </summary>
        // A fixed expectation, not the constant: the bound is 250 ms; this margin covers scheduling and the
        // budget's 20 ms polls, and a bound of 1 s or more fails (review r-linger-onp5-round2, mutant D).
        internal static readonly TimeSpan ReacquireLimit = TimeSpan.FromMilliseconds(1000);

        private static void WaitedForNobody(List<string> final, List<string> sweeps, TimeSpan elapsed)
        {
            final.Should().NotContain("exclusive").And.NotContain("main");
            sweeps.Should().Equal("detached", "bootstrap", "peer");
            elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "Dispose waits for nobody");
        }

        // K5: a kill at each cut of the checkpoint that Dispose runs, and at the step's own stages.
        [OneFileTheory]
        [InlineData("idle:entered")]
        [InlineData("crash:checkpoint-before-page-write")]
        [InlineData("crash:checkpoint-after-page-write")]
        [InlineData("crash:checkpoint-before-data-flush")]
        [InlineData("crash:checkpoint-after-data-flush")]
        [InlineData("crash:checkpoint-before-clear")]
        [InlineData("crash:checkpoint-after-clear")]
        [InlineData("idle:checkpointed")]
        public void Kill_during_the_idle_checkpoint_loses_no_acknowledged_commit(string cut)
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var peer = StartPeer(Lingering);
            peer.Do("open");
            for (var id = 2; id <= 4; id++) peer.Do("write:" + id);
            peer.Do("hold:" + cut);
            peer.Send("close");
            peer.Reply("at:" + cut.Substring(cut.IndexOf(':') + 1));
            peer.Kill();
            for (var repeat = 0; repeat < 2; repeat++)
            {
                using var db = new LiteDatabase(Connection(0));
                Docs(db).Should().Equal("1=saved", "2=peer", "3=peer", "4=peer");
            }
            LogEmpty.Should().BeTrue("the next opener recovered and truncated");
            DataFileAlone().Should().Equal("1=saved", "2=peer", "3=peer", "4=peer");
        }

        // K6, under the rule of the fix round after review r-linger-onp5: a writable last connection
        // completes the data file whether or not it wrote; without a tenure it takes one again (bounded).
        [OneFileFact]
        public void Connection_that_never_wrote_and_is_disposed_last_completes_the_data_file()
        {
            SharedMemoryReaderTable table = null;
            {
                var reader = new LiteDatabase(Connection(Lingering));
                var writer = new LiteDatabase(Connection(Lingering));
                table = Engine(writer).MappedReaderTable;
                writer.GetCollection("docs").Insert(Row(1));
                Docs(reader).Should().Equal("1=saved");
                IdleStages(() => writer.Dispose()).Should().Equal("skip:not-due");
                LogEmpty.Should().BeFalse("a connection that is not the last one attempts nothing");
                table.Closed.Should().BeFalse();
                IdleStages(() => reader.Dispose()).Should().Equal("due", "reacquire", "entered", "checkpointed");
            }
            // The step completed and truncated: the participant is clean and lingers.
            table.Idle.Should().BeTrue();
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().Equal("1=saved");
        }

        // K7: the checkpoint cannot enter because another process took what it needs.
        [OneFileFact]
        public void Peer_that_takes_the_writer_before_the_step_enters_is_never_waited_for()
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var peer = StartPeer(0);
            var events = Listen();
            SharedMemoryReaderTable table = null;
            var elapsed = new Stopwatch();
            var final = new List<string>();
            List<string> sweeps = null;
            SharedMemoryFinalClose.FinalCloseStage = stage => final.Add(stage);
            var stages = IdleStages(() => sweeps = SweepStages(() =>
            {
                var db = new LiteDatabase(Connection(Lingering));
                table = Engine(db).MappedReaderTable;
                db.GetCollection("docs").Insert(Row(2));
                Action dispose = () => db.Dispose();
                dispose.Should().NotThrow();
                elapsed.Stop();
            }), stage =>
            {
                if (stage != "due") return;
                // Between "no other process" and entering: the peer attaches, which ends our
                // tenure, and then holds the writer in an explicit transaction.
                peer.Do("open");
                peer.Do("begin");
                elapsed.Start();
            });
            SharedMemoryFinalClose.FinalCloseStage = null;
            // One reacquisition, bounded: the peer holds the writer for longer.
            stages.Should().Equal("due", "reacquire", "reacquire-timeout", "skip:no-tenure");
            SharedEngine.LastReacquireWait.Should().BeLessThan(ReacquireLimit);
            WaitedForNobody(final, sweeps, elapsed.Elapsed);
            table.Idle.Should().BeFalse();
            table.Closed.Should().BeTrue("the participant does not linger");
            events.Skips(Filename).Should().Equal(SharedIdleSkip.NoTenureNotAlone);
            peer.Do("rollback");
            peer.Do("close").Should().Be("closed:0");
            peer.Exit();
            DataFileAlone().Should().Equal("1=saved", "2=saved");
        }

        // K8.
        [OneFileTheory]
        [InlineData(Lingering)]
        [InlineData(0)]
        public void Open_transaction_of_another_thread_is_discarded_as_without_linger(int linger)
        {
            SharedMemoryReaderTable table = null;
            var stages = IdleStages(() =>
            {
                var db = new LiteDatabase(Connection(linger));
                table = Engine(db).MappedReaderTable;
                db.GetCollection("docs").Insert(Row(1));
                var worker = new Thread(() =>
                {
                    db.BeginTrans();
                    db.GetCollection("docs").Insert(Row(2, "uncommitted"));
                });
                worker.Start();
                worker.Join();
                db.Dispose();
            });
            if (linger == 0) stages.Should().BeEmpty();
            else stages.Should().Equal("due", "skip:no-tenure");
            table.Closed.Should().BeTrue();
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().Equal("1=saved");
        }

        // K10.
        [OneFileFact]
        public void Uncertain_engine_is_never_checkpointed_by_dispose()
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var events = Listen();
            SharedMemoryReaderTable table = null;
            var stages = IdleStages(() =>
            {
                var db = new LiteDatabase(Connection(Lingering));
                var engine = Engine(db);
                table = engine.MappedReaderTable;
                db.GetCollection("docs").Insert(Row(2));
                var state = State(Core(engine));
                state.SimulateDiskWriteFail = _ => throw new IOException("injected append failure");
                state.AtCrashPoint = stage => { if (stage == "wal-before-failed-append-truncate") throw new IOException("injected failed truncation"); };
                Action write = () => db.GetCollection("docs").Insert(Row(3));
                write.Should().Throw<IOException>();
                Action dispose = () => db.Dispose();
                dispose.Should().NotThrow();
            });
            stages.Should().NotContain("entered").And.NotContain("checkpointed");
            // Nothing was attempted and nothing failed here: the final close declined the uncertain image.
            events.For(Filename).Should().BeEmpty();
            events.Skips(Filename).Should().Equal(SharedIdleSkip.FinalCloseDeclined);
            table.Idle.Should().BeFalse();
            table.Closed.Should().BeTrue();
            using var cold = new LiteDatabase(Filename);
            Docs(cold).Should().Equal("1=saved", "2=saved");
        }

        // K11.
        [OneFileFact]
        public void Dispose_from_inside_a_call_of_the_connection_attempts_nothing()
        {
            SharedMemoryReaderTable table = null;
            LiteDatabase db = null;
            IEnumerable<BsonDocument> Rows()
            {
                yield return Row(2);
                db.Dispose();
            }
            var stages = IdleStages(() =>
            {
                db = new LiteDatabase(Connection(Lingering));
                table = Engine(db).MappedReaderTable;
                db.GetCollection("docs").Insert(Row(1));
                try { db.GetCollection("docs").InsertBulk(Rows()); }
                catch (Exception) { /* The outer call's fate is the one it has without linger. */ }
            });
            stages.Should().Equal("skip:reentrant");
            table.Idle.Should().BeFalse();
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
            using var cold = new LiteDatabase(Filename);
            Docs(cold).Should().Contain("1=saved");
        }

        // K12.
        [OneFileFact]
        public void Truncation_prevented_by_a_bootstrap_holder_means_no_linger()
        {
            var events = Listen();
            SharedMemoryReaderTable table = null;
            using var holding = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                using var bootstrap = SharedMutexFactory.Create(SharedMutexNameFactory.CreateUsingSha1(
                    SharedMemoryAuthority.PathFor(Filename)) + ".Bootstrap");
                bootstrap.WaitOne();
                holding.Set();
                release.Wait(TimeSpan.FromSeconds(20));
                bootstrap.ReleaseMutex();
            });
            var bound = SharedLogSweep.BootstrapWait;
            SharedLogSweep.BootstrapWait = TimeSpan.FromMilliseconds(100);
            try
            {
                var stages = IdleStages(() =>
                {
                    var db = new LiteDatabase(Connection(Lingering));
                    table = Engine(db).MappedReaderTable;
                    db.GetCollection("docs").Insert(Row(1));
                    holder.Start();
                    holding.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                    db.Dispose();
                });
                // The checkpoint ran but could not take the truncate lease: everything is in
                // the data file, the WAL stays, and a participant with WAL content never lingers.
                stages.Should().Equal("due", "entered", "checkpointed");
                table.Idle.Should().BeFalse();
                table.Closed.Should().BeTrue();
                LogEmpty.Should().BeFalse();
                DataFileAlone().Should().Equal("1=saved");
                events.Skips(Filename).Should().Equal(SharedIdleSkip.SweepTimeout);
                events.For(Filename).Should().BeEmpty();
            }
            finally
            {
                SharedLogSweep.BootstrapWait = bound;
                release.Set();
                holder.Join();
            }
            using var cold = new LiteDatabase(Connection(0));
            Docs(cold).Should().Equal("1=saved");
        }
    }
}
#endif
