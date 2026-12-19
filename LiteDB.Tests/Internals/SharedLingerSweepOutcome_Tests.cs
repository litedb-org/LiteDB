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
    /// Review round 2, D-1: a sweep that ran alone makes this process the last to leave. If its
    /// own cold close still leaves WAL content, that is reported with the reason that is true,
    /// whether or not this participant committed. Never silent, never the idle step's reason.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerSweepOutcome_Tests : SharedLingerDutyFixture
    {
        // The reviewer's reproduction, with a real second process. Failing-first on d85fb2c43:
        // no event when the parent only read, "peer-attached" when it committed.
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Sweep_that_ran_alone_with_checkpoint_pragma_zero_reports_checkpoint_disabled(bool parentCommits)
        {
            using (var seed = new LiteDatabase(Connection(0)))
            {
                seed.GetCollection("docs").Insert(Row(1));
                seed.CheckpointSize = 0;
            }
            var peer = StartPeer(0);
            var events = Listen();
            var db = new LiteDatabase(Connection(Lingering));
            var table = Engine(db).MappedReaderTable;
            if (parentCommits) db.GetCollection("docs").Insert(Row(3));
            else Docs(db).Should().Equal("1=saved");
            peer.Do("open");
            peer.Do("write:2");
            string peerClosed = null;
            var sweeps = SweepStages(() => db.Dispose(), stage =>
            {
                // We have detached. Now the peer leaves too: alone, and CHECKPOINT = 0 keeps the WAL.
                if (stage != "detached" || peerClosed != null) return;
                peerClosed = peer.Do("close");
                peer.Exit();
            });
            peerClosed.Should().NotBe("closed:0");
            sweeps.Should().Equal("detached", "bootstrap", "alone", "swept");
            table.Closed.Should().BeTrue();
            LogEmpty.Should().BeFalse("CHECKPOINT = 0: the sweep's cold close checkpoints nothing");
            // We were the last writable process to leave, and committed content is still in the WAL.
            events.Skips(Filename).Should().Equal(SharedIdleSkip.CheckpointDisabled);
            events.For(Filename).Should().BeEmpty();
        }

        /// <summary>
        /// One process whose final close is not alone (another thread holds the bootstrap mutex
        /// until we have detached) and whose sweep then runs alone. <paramref name="cold"/> sees
        /// the stages of the sweep's own cold close.
        /// </summary>
        private (List<string> Sweeps, Events Events) SweepAlone(Action<string> cold)
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var events = Listen();
            using var holding = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                using var bootstrap = SharedMutexFactory.Create(SharedMutexNameFactory.CreateUsingSha1(
                    SharedMemoryAuthority.PathFor(Filename)) + ".Bootstrap");
                bootstrap.WaitOne();
                holding.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                bootstrap.ReleaseMutex();
            });
            var db = new LiteDatabase(Connection(Lingering));
            db.GetCollection("docs").Insert(Row(2));
            holder.Start();
            holding.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
            var inCold = false;
            SharedMemoryFinalClose.FinalCloseStage = stage => { if (inCold) cold(stage); };
            List<string> sweeps;
            try
            {
                sweeps = SweepStages(() =>
                {
                    Action dispose = () => db.Dispose();
                    dispose.Should().NotThrow();
                }, stage =>
                {
                    if (stage == "detached")
                    {
                        release.Set();
                        holder.Join();
                    }
                    if (stage == "alone") inCold = true;
                });
            }
            finally
            {
                SharedMemoryFinalClose.FinalCloseStage = null;
                release.Set();
            }
            return (sweeps, events);
        }

        [OneFileFact]
        public void Sweep_whose_cold_close_cannot_take_the_main_mutex_reports_declined()
        {
            using var holding = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            Thread holder = null;
            var (sweeps, events) = SweepAlone(stage =>
            {
                if (stage != "exclusive" || holder != null) return;
                holder = new Thread(() =>
                {
                    using var main = SharedMutexFactory.Create(SharedMutexNameFactory.Create(Filename, default));
                    main.WaitOne();
                    holding.Set();
                    release.Wait(TimeSpan.FromSeconds(30));
                    main.ReleaseMutex();
                });
                holder.Start();
                holding.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
            });
            release.Set();
            holder.Should().NotBeNull();
            holder.Join();
            sweeps.Should().Equal("detached", "bootstrap", "alone", "swept");
            LogEmpty.Should().BeFalse();
            events.Skips(Filename).Should().Equal(SharedIdleSkip.FinalCloseDeclined);
            events.For(Filename).Should().BeEmpty();
            using (var next = new LiteDatabase(Connection(0))) Docs(next).Should().Equal("1=saved", "2=saved");
        }

        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Sweep_whose_cold_close_fails_reports_a_failure(bool insideCheckpoint)
        {
            var opened = false;
            EngineState.SimulateProcessCrash = stage =>
            {
                if (insideCheckpoint && opened && stage == "checkpoint-after-page-write") throw new IOException("injected cold close failure");
            };
            var (sweeps, events) = SweepAlone(stage =>
            {
                if (stage == "opened") opened = true;
                if (!insideCheckpoint && stage == "write") throw new IOException("injected cold close failure");
            });
            EngineState.SimulateProcessCrash = null;
            sweeps.Should().Equal("detached", "bootstrap", "alone");
            LogEmpty.Should().BeFalse();
            var raised = events.For(Filename).Should().ContainSingle().Subject;
            raised.Type.Should().Be(typeof(IOException).FullName);
            raised.Message.Should().Contain("injected cold close failure");
            events.Skips(Filename).Should().BeEmpty("a failure is the one event of this close");
            for (var repeat = 0; repeat < 2; repeat++)
            {
                using var next = new LiteDatabase(Filename);
                Docs(next).Should().Equal("1=saved", "2=saved");
            }
        }

        // Whatever the cold close believes: if content is in the WAL when the sweep is over, it is reported.
        [OneFileFact]
        public void Sweep_that_ran_alone_and_finds_content_afterwards_is_never_silent()
        {
            var (sweeps, events) = SweepAlone(stage =>
            {
                if (stage == "checkpointed") File.WriteAllBytes(Log, new byte[8192]);
            });
            sweeps.Should().Equal("detached", "bootstrap", "alone", "swept");
            LogEmpty.Should().BeFalse();
            events.Skips(Filename).Should().Equal(SharedIdleSkip.FinalCloseDeclined);
        }

        // The ordinary outcome: the sweep ran alone, the WAL is empty, nothing is reported.
        [OneFileFact]
        public void Sweep_that_ran_alone_and_emptied_the_wal_reports_nothing()
        {
            var (sweeps, events) = SweepAlone(_ => { });
            sweeps.Should().Equal("detached", "bootstrap", "alone", "swept");
            LogEmpty.Should().BeTrue();
            events.Skips(Filename).Should().BeEmpty();
            events.For(Filename).Should().BeEmpty();
            DataFileAlone().Should().Equal("1=saved", "2=saved");
        }
    }
}
#endif
