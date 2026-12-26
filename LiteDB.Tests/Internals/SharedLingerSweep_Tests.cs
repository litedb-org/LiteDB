#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// The post-detach sweep (design v2.1 section 3.5, tests K13 to K16): among processes that
    /// leave, the last one to detach empties the WAL. Second processes are real.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerSweep_Tests : SharedLingerDutyFixture
    {
        // A second handle on the bootstrap mutex for the whole test. The Unix runtime releases a
        // named mutex when its owner closes the last handle of the process, which would hide a
        // sweep that forgot to release; Windows never does.
        private readonly Mutex _bootstrapHandle;

        public SharedLingerSweep_Tests() => _bootstrapHandle = SharedMutexFactory.Create(
            SharedMutexNameFactory.CreateUsingSha1(SharedMemoryAuthority.PathFor(Filename)) + ".Bootstrap");

        public override void Dispose()
        {
            _bootstrapHandle.Dispose();
            base.Dispose();
        }

        // K13, forced: our final close has failed to become exclusive and we are still attached
        // while the peer runs its whole close. Failing-first on S1: the WAL stayed behind.
        // Phase 5 detaches a final close that won the bootstrap mutex before it releases it, so a
        // peer that closes during that detach only waits out its sweep bound. Here our final close
        // fails at its bootstrap try instead (this test thread holds the mutex until then), and
        // detaches without it, as a close that lost the try does. Since the fix round after review
        // r-linger-onp5 the peer, seeing us leaving, makes its one tenure reacquisition: main is held
        // here until the peer has closed, so it times out and the peer's step leaves the WAL too.
        [OneFileFact]
        public void Two_processes_that_leave_together_still_empty_the_wal()
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var peer = StartPeer(Lingering);
            peer.Do("open");
            peer.Do("write:2");
            var db = new LiteDatabase(Connection(Lingering));
            db.GetCollection("docs").Insert(Row(3));
            var events = Listen();
            var final = new List<string>();
            var sweeps = new List<string>();
            string peerClosed = null;
            using var detaching = new ManualResetEventSlim();
            using var released = new ManualResetEventSlim();
            SharedLogSweep.SweepStage = stage => { lock (sweeps) sweeps.Add(stage); }; // S2
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                lock (final) final.Add(stage);
                // Slot cleared, mapping and shared DMS still held: the peer cannot be alone either.
                if (stage != "slot-cleared" || peerClosed != null) return;
                detaching.Set();
                released.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                // Our tenure has ended (Dispose), so main is free to hold through the peer's close.
                using (new SharedLingerMainHold(Filename)) peerClosed = peer.Do("close");
                // Released: our sweep's cold open needs main.
            };
            Exception thrown = null;
            var disposing = new Thread(() => { try { db.Dispose(); } catch (Exception error) { thrown = error; } });
            _bootstrapHandle.WaitOne();
            try
            {
                disposing.Start();
                detaching.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue("our final close lost its bootstrap try and detaches");
            }
            finally
            {
                _bootstrapHandle.ReleaseMutex();
                released.Set();
            }
            disposing.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
            thrown.Should().BeNull();
            SharedMemoryFinalClose.FinalCloseStage = null;
            SharedLogSweep.SweepStage = null; // S2
            final.TakeWhile(stage => stage != "slot-cleared").Should().NotContain("exclusive", "our own final close was not alone");
            peerClosed.Should().NotBe("closed:0", "the peer could not truncate next to us");
            LogEmpty.Should().BeTrue("the last process to detach empties the WAL");
            events.Skips(Filename).Should().BeEmpty("the close completed the file: whatever was skipped on the way is not a lapse");
            events.For(Filename).Should().BeEmpty();
            DataFileAlone().Should().Equal("1=saved", "2=peer", "3=saved");
            // Exactly one sweep did storage work: ours. The peer's stopped at its probe.
            sweeps.Should().Equal("detached", "bootstrap", "alone", "swept"); // S2
            BootstrapWasReleased();
            peer.Seen("sweep").Should().Equal("detached", "bootstrap", "peer"); // S2
            peer.Seen("idle").Should().Equal("due", "reacquire", "reacquire-timeout", "skip:no-tenure");
            peer.Exit();
            // The sweep left nothing held: another process attaches and leaves at once.
            var late = StartPeer(0);
            late.Do("open");
            late.Do("read").Should().Be("read:3");
            late.Do("close").Should().Be("closed:0");
            late.Exit();
        }

        // K14.
        [OneFileFact]
        public void Sweep_next_to_an_attached_process_opens_no_storage_and_leaves_the_duty_to_it()
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var third = StartPeer(Lingering);
            third.Do("open");
            third.Do("read").Should().Be("read:1");
            var final = new List<string>();
            SharedMemoryFinalClose.FinalCloseStage = stage => final.Add(stage);
            var sweeps = SweepStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering));
                db.GetCollection("docs").Insert(Row(2));
            });
            SharedMemoryFinalClose.FinalCloseStage = null;
            sweeps.Should().Equal("detached", "bootstrap", "peer");
            final.Should().NotContain("exclusive").And.NotContain("write", "neither the close nor its sweep opened storage");
            LogEmpty.Should().BeFalse();
            var second = StartPeer(Lingering);
            second.Do("open");
            second.Do("write:3");
            second.Do("close").Should().NotBe("closed:0");
            second.Seen("sweep").Should().Equal("detached", "bootstrap", "peer");
            second.Exit();
            // The process that is still attached truncates when it leaves, although it never wrote.
            third.Do("close").Should().Be("closed:0");
            third.Seen("sweep").Should().BeEmpty("a close that was alone has nothing to sweep");
            third.Exit();
            DataFileAlone().Should().Equal("1=saved", "2=saved", "3=peer");
        }

        // K15, with the production bound.
        [OneFileFact]
        public void Sweep_gives_up_at_its_bound_when_the_bootstrap_mutex_stays_busy()
        {
            SharedLogSweep.BootstrapWait.Should().Be(TimeSpan.FromSeconds(2));
            var events = Listen();
            using var holding = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = BootstrapHolder(holding, release);
            var db = new LiteDatabase(Connection(Lingering));
            db.GetCollection("docs").Insert(Row(1));
            holder.Start();
            try
            {
                holding.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                var elapsed = Stopwatch.StartNew();
                var sweeps = SweepStages(() =>
                {
                    Action dispose = () => db.Dispose();
                    dispose.Should().NotThrow();
                });
                elapsed.Stop();
                sweeps.Should().Equal("detached");
                elapsed.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(1.9)).And.BeLessThan(TimeSpan.FromSeconds(6));
                // Not a failure: the holder of the mutex is attaching or sweeping, and owns the duty.
                events.Skips(Filename).Should().Equal(SharedIdleSkip.SweepTimeout);
                events.For(Filename).Should().BeEmpty();
                LogEmpty.Should().BeFalse();
            }
            finally
            {
                release.Set();
                holder.Join();
            }
            using (var next = new LiteDatabase(Connection(0))) Docs(next).Should().Equal("1=saved");
            LogEmpty.Should().BeTrue("the next opener recovered and truncated");
        }

        // K16: a kill at each point of the sweep; "bootstrap" and "alone" die holding the bootstrap mutex.
        // Phase 5 detaches a final close that won the bootstrap mutex before it releases it. So that
        // the peer is still attached, without the mutex, while we sweep, its final close loses the
        // bootstrap try (this test thread holds the mutex), and ours does too, until our sweep starts.
        [OneFileTheory]
        [InlineData("detached", false)]
        [InlineData("bootstrap", false)]
        [InlineData("alone", false)]
        [InlineData("swept", true)]
        public void Kill_during_the_sweep_leaves_the_wal_to_the_next_opener(string cut, bool swept)
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var peer = StartPeer(Lingering);
            peer.Do("open");
            peer.Do("write:2");
            var db = new LiteDatabase(Connection(Lingering));
            // Our close finds the tenure of the insert, however long the peer takes in between.
            LiteDB.Tests.DatabaseEngine.Shared(db).PinIdleLimit = SharedOneFilePublicationFixture.LongIdle;
            db.GetCollection("docs").Insert(Row(3));
            peer.Do("hold:final:slot-cleared");
            peer.Do("hold:sweep:" + cut);
            var events = Listen();
            List<string> sweeps = null, idle = null;
            using var sweeping = new ManualResetEventSlim();
            using var released = new ManualResetEventSlim();
            Exception thrown = null;
            var disposing = new Thread(() =>
            {
                try
                {
                    idle = IdleStages(() => sweeps = SweepStages(() => db.Dispose(), stage =>
                    {
                        if (stage != "detached") return;
                        sweeping.Set();
                        released.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                    }));
                }
                catch (Exception error) { thrown = error; }
            });
            _bootstrapHandle.WaitOne();
            try
            {
                peer.Send("close");
                // The peer's final close was not alone and it is still attached: neither are we.
                peer.Reply("at:slot-cleared");
                disposing.Start();
                sweeping.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue("our final close was not alone either");
            }
            finally
            {
                _bootstrapHandle.ReleaseMutex();
                released.Set();
            }
            disposing.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
            thrown.Should().BeNull();
            sweeps.Should().Equal("detached", "bootstrap", "peer");
            // The peer's slot is cleared, so it is not in use: our idle checkpoint ran, and only backfilled
            // (the bootstrap mutex was busy for its truncation). Our sweep found the peer attached.
            idle.Should().Equal("due", "entered", "checkpointed");
            events.Skips(Filename).Should().Equal(SharedIdleSkip.SweepOwnedByOther);
            DataFileAlone().Should().Equal("1=saved", "2=peer", "3=saved");
            peer.Send("continue");
            peer.Reply("at:" + cut);
            peer.Kill();
            LogEmpty.Should().Be(swept, "only a sweep that ran to its end has emptied the WAL");
            for (var repeat = 0; repeat < 2; repeat++)
            {
                using var next = new LiteDatabase(Connection(0));
                Docs(next).Should().Equal("1=saved", "2=peer", "3=saved");
            }
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().Equal("1=saved", "2=peer", "3=saved");
        }

        [OneFileTheory]
        [InlineData(typeof(IOException))]
        [InlineData(typeof(InvalidOperationException))]
        public void Sweep_failure_is_reported_and_never_thrown(Type type)
        {
            var events = Listen();
            using var holding = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = BootstrapHolder(holding, release);
            var db = new LiteDatabase(Connection(Lingering));
            db.GetCollection("docs").Insert(Row(1));
            holder.Start();
            holding.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
            SharedMemoryReaderTable table = Engine(db).MappedReaderTable;
            var sweeps = SweepStages(() =>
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
                if (stage == "bootstrap") throw (Exception)Activator.CreateInstance(type, "injected sweep failure");
            });
            sweeps.Should().Equal("detached", "bootstrap");
            events.For(Filename).Should().Equal(("IdleCheckpointFailed", type.FullName, "injected sweep failure"));
            events.Skips(Filename).Should().BeEmpty("the failure was reported; one event per close");
            table.Closed.Should().BeTrue("the participant is released although its sweep failed");
            LogEmpty.Should().BeFalse();
            // The bootstrap mutex was released on the way out: the next opener recovers and truncates.
            BootstrapWasReleased();
            using (var next = new LiteDatabase(Connection(0))) Docs(next).Should().Equal("1=saved");
            LogEmpty.Should().BeTrue();
        }

        // A sweep that found us attached still holds the bootstrap mutex for a moment; a try
        // instead of a wait there would leave the WAL to nobody.
        [OneFileFact]
        public void Sweep_waits_for_a_sweep_that_is_about_to_give_up()
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var peer = StartPeer(Lingering);
            peer.Do("open");
            peer.Do("write:2");
            var db = new LiteDatabase(Connection(Lingering));
            db.GetCollection("docs").Insert(Row(3));
            peer.Do("hold:sweep:peer");
            peer.Send("close");
            // The peer detached, took the bootstrap mutex, saw us attached, and still holds the mutex.
            peer.Reply("at:peer");
            using var detached = new ManualResetEventSlim();
            List<string> sweeps = null;
            var disposing = new Thread(() => sweeps = SweepStages(() => db.Dispose(), stage => { if (stage == "detached") detached.Set(); }));
            disposing.Start();
            detached.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
            // Our sweep is now waiting for that mutex (or, without the wait, already gave up).
            SpinWait.SpinUntil(() => (disposing.ThreadState & (System.Threading.ThreadState.WaitSleepJoin | System.Threading.ThreadState.Stopped)) != 0,
                TimeSpan.FromSeconds(10)).Should().BeTrue();
            peer.Send("continue");
            peer.Reply("closed:");
            disposing.Join(TimeSpan.FromSeconds(20)).Should().BeTrue();
            sweeps.Should().Equal("detached", "bootstrap", "alone", "swept");
            LogEmpty.Should().BeTrue();
            peer.Exit();
            DataFileAlone().Should().Equal("1=saved", "2=peer", "3=saved");
        }

        // The sweep's own conditions, one test each.
        [OneFileFact]
        public void Close_that_left_no_wal_content_stops_before_the_bootstrap_mutex()
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            SharedMemoryReaderTable table;
            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                table = Engine(db).MappedReaderTable;
                Docs(db).Should().Equal("1=saved");
            }
            table.Idle.Should().BeTrue();
            var peer = StartPeer(0);
            peer.Do("open");
            peer.Do("read");
            // The drain's stamp is valid, its final close is not alone, and nothing is in the WAL.
            SweepStages(() => LiteDatabase.ReleaseIdle(Filename)).Should().Equal("detached");
            table.Closed.Should().BeTrue();
            peer.Do("close").Should().Be("closed:0");
            peer.Exit();
        }

        [OneFileFact]
        public void Read_only_participant_never_sweeps()
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var peer = StartPeer(0);
            peer.Do("open");
            SharedMemoryReaderTable table = null;
            var sweeps = SweepStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering, readOnly: true));
                table = Engine(db).MappedReaderTable;
                Docs(db).Should().Equal("1=saved");
                peer.Do("write:2");
                Docs(db).Should().Equal("1=saved", "2=peer");
            });
            // WAL content next to an attached writer: not clean, the close is not alone, and a
            // participant that cannot write has no sweep.
            table.Closed.Should().BeTrue();
            LogEmpty.Should().BeFalse();
            sweeps.Should().BeEmpty();
            peer.Do("close").Should().Be("closed:0");
            peer.Exit();
        }

        [OneFileFact]
        public void Sweep_never_opens_a_different_file_that_took_the_name()
        {
            var other = Path.Combine(_directory, "other.db");
            using (var foreign = new LiteDatabase(other)) foreign.GetCollection("docs").Insert(Row(9, "foreign"));
            var replacement = File.ReadAllBytes(other);
            var events = Listen();
            using var holding = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = BootstrapHolder(holding, release);
            var db = new LiteDatabase(Connection(Lingering));
            db.GetCollection("docs").Insert(Row(1));
            holder.Start();
            holding.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
            var replaced = false;
            var sweeps = SweepStages(() => db.Dispose(), stage =>
            {
                if (stage != "detached") return;
                // Not alone at the final close; alone, on another file, by the time the sweep probes.
                try
                {
                    // One step, so a refusal leaves the admitted file in place.
                    File.Move(other, Filename, overwrite: true);
                    replaced = true;
                }
                catch (Exception error) when (WindowsFileRelease.IsWindows && (error is IOException || error is UnauthorizedAccessException))
                {
                    // Windows refuses the replacement while the admission handle is open.
                }
                release.Set();
                holder.Join();
            });
            if (!replaced)
            {
                sweeps.Should().Equal("detached", "bootstrap", "alone", "swept");
                return;
            }
            sweeps.Should().Equal("detached", "bootstrap");
            File.ReadAllBytes(Filename).Should().Equal(replacement, "the sweep never touches a file it was not admitted to");
            events.Skips(Filename).Should().Equal(SharedIdleSkip.FinalCloseDeclined);
        }

        // A participant that is not a process attaching (the exclusive requester of a later slice
        // maps under shared DMS without the bootstrap mutex) can appear after the sweep's probe.
        [OneFileFact]
        public void Sweep_that_meets_a_dms_holder_after_its_probe_attaches_once_and_never_nests()
        {
            var events = Listen();
            using var holding = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = BootstrapHolder(holding, release);
            var db = new LiteDatabase(Connection(Lingering));
            db.GetCollection("docs").Insert(Row(1));
            holder.Start();
            holding.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
            DatabaseFileLock dms = null;
            try
            {
                var sweeps = SweepStages(() => db.Dispose(), stage =>
                {
                    if (stage == "detached")
                    {
                        release.Set();
                        holder.Join();
                    }
                    if (stage != "alone") return;
                    dms = new DatabaseFileLock(SharedMemoryAuthority.PathFor(Filename), false, false);
                    dms.Lock(SharedMemoryLayout.Dms, exclusive: false);
                });
                // The cold participant was not alone and has linger disabled: its close does not sweep again.
                sweeps.Should().Equal("detached", "bootstrap", "alone", "swept");
                events.Skips(Filename).Should().Equal(SharedIdleSkip.SweepOwnedByOther);
                LogEmpty.Should().BeFalse("nobody truncates next to a holder of shared DMS");
            }
            finally { dms?.Dispose(); }
            BootstrapWasReleased();
            using (var next = new LiteDatabase(Connection(0))) Docs(next).Should().Equal("1=saved");
            LogEmpty.Should().BeTrue();
        }

        /// <summary>Another thread takes the bootstrap mutex at once, and finds it released, not abandoned.</summary>
        private void BootstrapWasReleased()
        {
            Exception error = null;
            var acquired = false;
            var probe = new Thread(() =>
            {
                try
                {
                    using var bootstrap = SharedMutexFactory.Create(SharedMutexNameFactory.CreateUsingSha1(
                        SharedMemoryAuthority.PathFor(Filename)) + ".Bootstrap");
                    acquired = bootstrap.WaitOne(0);
                    if (acquired) bootstrap.ReleaseMutex();
                }
                catch (Exception caught) { error = caught; }
            });
            probe.Start();
            probe.Join();
            error.Should().BeNull("the sweep releases the bootstrap mutex; closing its handle while owning it abandons the mutex");
            acquired.Should().BeTrue();
        }

        private Thread BootstrapHolder(ManualResetEventSlim holding, ManualResetEventSlim release) => new Thread(() =>
        {
            using var bootstrap = SharedMutexFactory.Create(SharedMutexNameFactory.CreateUsingSha1(
                SharedMemoryAuthority.PathFor(Filename)) + ".Bootstrap");
            bootstrap.WaitOne();
            holding.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            bootstrap.ReleaseMutex();
        });
    }
}
#endif
