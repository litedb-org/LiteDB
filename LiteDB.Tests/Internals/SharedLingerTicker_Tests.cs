#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Shared linger slice S3a (design v2.3 sections 5.3, 5.4, 7.1): the idle marker, the one
    /// process-wide ticker, the drain worker and the cap. The clock is injected; the timer is real.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerTicker_Tests : SharedLingerDutyFixture
    {
        private long _offset;

        public SharedLingerTicker_Tests() => SharedIdleTicker.Clock = () => Environment.TickCount64 + Interlocked.Read(ref _offset);

        public override void Dispose()
        {
            SharedIdleTicker.TickerStage = null;
            SharedParticipantRegistry.AttachStage = null;
            base.Dispose();
            SharedIdleTicker.Clock = null;
        }

        /// <summary>Every interval that began before now ends now (the real timer sees it within a tick).</summary>
        private void Expire() => Interlocked.Add(ref _offset, 2L * Lingering);

        private string Other(string name) => Path.Combine(_directory, name);

        private static ConnectionString At(string filename, int linger) => new ConnectionString
        {
            Filename = filename, Connection = ConnectionType.Shared, SharedOneFile = true, SharedLinger = linger
        };

        /// <summary>A read request on a writable connection: its participant lingers.</summary>
        private static SharedMemoryReaderTable IdleTable(string filename, int linger = Lingering)
        {
            SharedMemoryReaderTable table;
            using (var db = new LiteDatabase(At(filename, linger)))
            {
                db.GetCollection("docs").Count();
                table = Engine(db).MappedReaderTable;
            }
            table.Idle.Should().BeTrue();
            return table;
        }

        private static (string Name, bool Pool) Current() => (Thread.CurrentThread.Name, Thread.CurrentThread.IsThreadPoolThread);
        private static readonly (string, bool) QuickLane = (SharedIdleTicker.WorkerName + " (unchanged)", false);
        private static readonly (string, bool) SlowLane = (SharedIdleTicker.WorkerName, false);

        // Another process commits while the participant of Filename is idle: its content words move.
        private void CommitElsewhere()
        {
            var peer = StartPeer(0);
            peer.Do("open");
            peer.Do("write:2");
            peer.Do("close");
            peer.Exit();
        }

        [OneFileFact]
        public void Idle_marker_is_the_deadline_while_idle_zero_when_reused_and_the_drain_start_when_draining()
        {
            var before = SharedIdleTicker.Now;
            var table = IdleTable(Filename);
            table.IdleUntilWord.Should().BeInRange(before + Lingering, SharedIdleTicker.Now + Lingering);
            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                Engine(db).MappedReaderTable.Should().BeSameAs(table);
                table.IdleUntilWord.Should().Be(0, "an opener clears the marker before it leaves the participant gate");
                SharedIdleTicker.Contains(table).Should().BeFalse("a participant in use is not watched by the ticker");
                db.GetCollection("docs").Insert(Row(1));
            }
            table.Idle.Should().BeTrue();
            SharedIdleTicker.Contains(table).Should().BeTrue();
            var deadline = table.IdleUntilWord;
            deadline.Should().BeGreaterThan(0);
            long atDrain = 0;
            using var reached = new ManualResetEventSlim();
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                if (stage != "begin" || reached.IsSet) return;
                atDrain = table.IdleUntilWord;
                reached.Set();
            };
            var due = SharedIdleTicker.Now + 2L * Lingering;
            Expire();
            reached.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("the interval ended");
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(5)).Should().BeTrue();
            atDrain.Should().BeInRange(due, SharedIdleTicker.Now, "T3 sets the marker to the start of the drain");
            atDrain.Should().BeGreaterThan(deadline);
        }

        [OneFileFact]
        public void Active_participants_and_linger_off_never_set_the_marker()
        {
            var atClose = new ConcurrentQueue<long>();
            SharedMemoryReaderTable table;
            using (var db = new LiteDatabase(Connection(0)))
            {
                table = Engine(db).MappedReaderTable;
                db.GetCollection("docs").Insert(Row(1));
                table.IdleUntilWord.Should().Be(0);
                SharedMemoryFinalClose.FinalCloseStage = stage => { if (stage == "begin") atClose.Enqueue(table.IdleUntilWord); };
            }
            SharedMemoryFinalClose.FinalCloseStage = null;
            atClose.Should().Equal(0L);
            table.Closed.Should().BeTrue();
            SharedIdleTicker.Contains(table).Should().BeFalse();
            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                var active = Engine(db).MappedReaderTable;
                db.GetCollection("docs").Insert(Row(2));
                active.IdleUntilWord.Should().Be(0, "a participant in use is not idle");
                SharedIdleTicker.Contains(active).Should().BeFalse();
            }
        }

        // Item 3 of S3a: the timer only changes state; drains and their sweeps run on the worker.
        [OneFileFact]
        public void Expiry_drain_and_its_sweep_run_on_the_drain_worker()
        {
            var table = IdleTable(Filename);
            var peer = StartPeer(0);
            peer.Do("open"); // attached: the drain's final close is not alone, so it sweeps
            var threads = new ConcurrentDictionary<string, (string, bool)>();
            SharedMemoryFinalClose.FinalCloseStage = stage => { if (stage == "begin") threads.TryAdd("final", Current()); };
            SharedLogSweep.SweepStage = stage => { if (stage == "detached") threads.TryAdd("sweep", Current()); };
            Expire();
            SpinWait.SpinUntil(() => table.Closed && threads.ContainsKey("sweep"), TimeSpan.FromSeconds(5)).Should().BeTrue();
            threads["final"].Should().Be(QuickLane);
            threads["sweep"].Should().Be(QuickLane);
            peer.Do("close");
            peer.Exit();
        }

        // P3: a tick at the deadline between an opener's validation and its lease.
        [OneFileTheory]
        [InlineData("validated")]
        [InlineData("retained")]
        public void Tick_at_the_deadline_between_validation_and_lease_leaves_the_opener_leased_or_cold(string at)
        {
            using (var seed = new LiteDatabase(Connection(Lingering))) seed.GetCollection("docs").Insert(Row(1));
            var table = IdleTable(Filename);
            var ticked = 0;
            SharedParticipantRegistry.AttachStage = stage =>
            {
                if (stage != at || Interlocked.Exchange(ref ticked, 1) != 0) return;
                Expire();
                SharedIdleTicker.Tick();
            };
            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                SharedParticipantRegistry.AttachStage = null;
                ticked.Should().Be(1);
                var now = Engine(db).MappedReaderTable;
                if (at == "retained")
                {
                    now.Should().BeSameAs(table, "the lease came first: nothing closed");
                    table.Closed.Should().BeFalse();
                }
                else
                {
                    now.Should().NotBeSameAs(table, "the tick came first: the opener waited for the close and went cold");
                    table.Closed.Should().BeTrue();
                }
                db.GetCollection("docs").Insert(Row(2));
                Docs(db).Should().Equal("1=saved", "2=saved");
            }
        }

        // P5: ReleaseIdle during a drain the tick started waits for it; a Direct open then succeeds.
        [OneFileFact]
        public async Task Release_during_a_drain_started_by_the_tick_waits_and_a_direct_open_then_succeeds()
        {
            using (var seed = new LiteDatabase(Connection(Lingering))) seed.GetCollection("docs").Insert(Row(1));
            var table = IdleTable(Filename);
            using var reached = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            (string, bool) drainThread = default;
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                if (stage != "exclusive" || reached.IsSet) return;
                drainThread = Current();
                reached.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The drain was not resumed.");
            };
            Task<bool> release = null;
            try
            {
                Expire();
                reached.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("the tick started the drain");
                release = Task.Run(() => SharedParticipantRegistry.ReleaseIdle(Filename));
                await Task.Delay(100);
                release.IsCompleted.Should().BeFalse("the release waits for the drain");
                table.Closed.Should().BeFalse();
            }
            finally
            {
                resume.Set();
                if (release != null) (await release).Should().BeFalse("the drain, not the release, closed it");
                SharedMemoryFinalClose.FinalCloseStage = null;
            }
            table.Closed.Should().BeTrue();
            drainThread.Should().Be(QuickLane);
            using var direct = new LiteDatabase(Filename);
            Docs(direct).Should().Equal("1=saved");
        }

        // P11: a registration between the callback's last evaluation and its re-arm decision.
        [OneFileFact]
        public void Registration_between_the_last_evaluation_and_the_rearm_decision_expires_on_time()
        {
            var first = IdleTable(Other("first.db"));
            SharedMemoryReaderTable late = null;
            using var registered = new ManualResetEventSlim();
            SharedIdleTicker.TickerStage = (stage, _) =>
            {
                if (stage != "evaluated" || registered.IsSet || first.Idle) return;
                // On the timer thread, inside the callback: the armed flag is still set, so this
                // registration does not arm a timer of its own.
                SharedIdleTicker.Armed.Should().BeTrue();
                late = IdleTable(Other("late.db"), 300);
                registered.Set();
            };
            Expire();
            registered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            SharedIdleTicker.TickerStage = null;
            late.Should().NotBeNull();
            SpinWait.SpinUntil(() => late.Closed, TimeSpan.FromSeconds(5)).Should().BeTrue("the re-armed timer covers the late registration");
            SpinWait.SpinUntil(() => !SharedIdleTicker.Armed, TimeSpan.FromSeconds(5)).Should().BeTrue("an empty set disarms");
            first.Closed.Should().BeTrue();
        }

        // P12: a participant whose evaluation throws drains; the process and the others are unaffected.
        [OneFileFact]
        public void Participant_whose_evaluation_throws_drains_and_the_others_are_unaffected()
        {
            var bad = IdleTable(Other("bad.db"));
            var good = IdleTable(Other("good.db"));
            SharedIdleTicker.TickerStage = (stage, table) =>
            {
                if (stage == "evaluate" && ReferenceEquals(table, bad)) throw new InvalidOperationException("evaluation failed");
            };
            SpinWait.SpinUntil(() => bad.Closed, TimeSpan.FromSeconds(5)).Should().BeTrue("a participant whose evaluation throws is due");
            Thread.Sleep(5 * SharedIdleTicker.TickMilliseconds);
            good.Idle.Should().BeTrue("its interval has not ended");
            SharedIdleTicker.TickerStage = null;
            Expire();
            SpinWait.SpinUntil(() => good.Closed, TimeSpan.FromSeconds(5)).Should().BeTrue("the ticker kept running");
        }

        // A drain that no worker can take runs where it was started: a participant that began to close must close.
        [OneFileFact]
        public void Drain_that_no_worker_can_take_runs_where_it_was_started()
        {
            var table = IdleTable(Filename);
            (string, bool) drainedOn = default;
            SharedIdleTicker.TickerStage = (stage, target) =>
            {
                if (stage == "queued" && ReferenceEquals(target, table)) throw new OutOfMemoryException("no worker thread");
            };
            SharedMemoryFinalClose.FinalCloseStage = stage => { if (stage == "begin") drainedOn = Current(); };
            Expire();
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(5)).Should().BeTrue();
            SharedIdleTicker.TickerStage = null;
            drainedOn.Item2.Should().BeTrue("the drain ran on the timer callback that could not hand it over");
            SpinWait.SpinUntil(() => !SharedIdleTicker.WorkerRunning, TimeSpan.FromSeconds(5)).Should().BeTrue("no worker was left with a queued participant");
            using var db = new LiteDatabase(Connection(Lingering));
            Engine(db).MappedReaderTable.Should().NotBeSameAs(table);
        }

        // P13: a coordinated drain that is held does not delay another participant's drain.
        [OneFileFact]
        public void Held_coordinated_drain_does_not_delay_another_participants_drain()
        {
            using (var seed = new LiteDatabase(Connection(Lingering))) seed.GetCollection("docs").Insert(Row(1));
            var coordinated = IdleTable(Filename);
            var other = IdleTable(Other("other.db"));
            using var held = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            (string, bool) heldOn = default;
            SharedIdleTicker.TickerStage = (stage, table) =>
            {
                if (stage != "drain" || !ReferenceEquals(table, coordinated)) return;
                heldOn = Current();
                held.Set();
                resume.Wait(TimeSpan.FromSeconds(10));
            };
            try
            {
                // From S3b the moved words alone start the coordinated drain at the next tick; the
                // hold is installed first so that drain is the one held.
                CommitElsewhere();
                Expire();
                held.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("the coordinated drain started");
                SpinWait.SpinUntil(() => other.Closed, TimeSpan.FromSeconds(2)).Should().BeTrue(
                    "the other participant drains while the coordinated drain is held, well inside the 2 s overdue rule");
                coordinated.Closed.Should().BeFalse();
            }
            finally { resume.Set(); }
            SpinWait.SpinUntil(() => coordinated.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
            SharedIdleTicker.TickerStage = null;
            heldOn.Should().Be(SlowLane);
            LogEmpty.Should().BeTrue("the coordinated drain finished and truncated the other process's commit");
            using var db = new LiteDatabase(Filename);
            Docs(db).Should().Equal("1=saved", "2=peer");
        }

        // P8 (the cap itself): the ninth idle participant makes the oldest leave at once; its
        // storage-free drain runs on the worker's unchanged lane, not on the disposing thread
        // (that thread may hold another participant's read-cache gate).
        [OneFileFact]
        public void Ninth_idle_participant_makes_the_oldest_leave_and_drain_on_the_worker()
        {
            var tables = new SharedMemoryReaderTable[SharedIdleTicker.Cap + 1];
            for (var i = 0; i < SharedIdleTicker.Cap; i++) tables[i] = IdleTable(Other("db" + i + ".db"));
            SharedIdleTicker.Count.Should().Be(SharedIdleTicker.Cap);
            tables[0].Closed.Should().BeFalse();
            (string, bool) drainedOn = default;
            var disposingThread = Environment.CurrentManagedThreadId;
            var onDisposingThread = false;
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                if (stage != "begin") return;
                drainedOn = Current();
                onDisposingThread = Environment.CurrentManagedThreadId == disposingThread;
            };
            tables[SharedIdleTicker.Cap] = IdleTable(Other("db" + SharedIdleTicker.Cap + ".db"));
            tables[0].Idle.Should().BeFalse("the oldest left the idle state when the ninth became idle");
            SharedIdleTicker.Contains(tables[0]).Should().BeFalse();
            SharedIdleTicker.Count.Should().Be(SharedIdleTicker.Cap);
            SpinWait.SpinUntil(() => tables[0].Closed, TimeSpan.FromSeconds(5)).Should().BeTrue();
            SharedMemoryFinalClose.FinalCloseStage = null;
            onDisposingThread.Should().BeFalse();
            drainedOn.Should().Be(QuickLane, "an unchanged oldest opens no storage and drains on the unchanged lane");
            for (var i = 1; i <= SharedIdleTicker.Cap; i++) tables[i].Idle.Should().BeTrue();
        }

        // Review C1-8-1 (I9): a drain that has not finished still holds its resources, so it counts
        // against the cap; while it runs a new idle entry is refused and closes at once. Held before
        // the close starts ("drain") and inside it ("final-close", review round 1 K2: the count may
        // drop only once the mapping and admission are released).
        [OneFileTheory]
        [InlineData("drain")]
        [InlineData("final-close")]
        public void Cap_counts_drains_that_have_not_finished(string holdAt)
        {
            var tables = new System.Collections.Generic.List<SharedMemoryReaderTable>();
            for (var i = 0; i < SharedIdleTicker.Cap; i++) tables.Add(IdleTable(Other("db" + i + ".db")));
            var oldest = tables[0];
            using var held = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            if (holdAt == "drain")
                SharedIdleTicker.TickerStage = (stage, table) =>
                {
                    if (stage != "drain" || !ReferenceEquals(table, oldest)) return;
                    held.Set();
                    resume.Wait(TimeSpan.FromSeconds(10));
                };
            else
                SharedMemoryFinalClose.FinalCloseStage = stage =>
                {
                    // The first final close from here on is the evicted oldest's, on the worker.
                    if (stage != "begin" || held.IsSet) return;
                    held.Set();
                    resume.Wait(TimeSpan.FromSeconds(10));
                };
            try
            {
                tables.Add(IdleTable(Other("db" + SharedIdleTicker.Cap + ".db")));
                held.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("the oldest was evicted and its drain is held");
                SharedMemoryReaderTable refused;
                using (var db = new LiteDatabase(At(Other("db" + (SharedIdleTicker.Cap + 1) + ".db"), Lingering)))
                {
                    db.GetCollection("docs").Count();
                    refused = Engine(db).MappedReaderTable;
                }
                tables.Add(refused);
                refused.Closed.Should().BeTrue("with 8 idle and one drain running, a tenth participant does not linger");
                SharedIdleTicker.Count.Should().Be(SharedIdleTicker.Cap);
                SharedIdleTicker.Draining.Should().Be(1);
                tables.FindAll(table => !table.Closed).Count.Should().Be(SharedIdleTicker.Cap + 1, "I9: 8 idle and the one drain");
            }
            finally { resume.Set(); }
            SpinWait.SpinUntil(() => oldest.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
            SharedIdleTicker.TickerStage = null;
            SharedMemoryFinalClose.FinalCloseStage = null;
            SpinWait.SpinUntil(() => SharedIdleTicker.Draining == 0, TimeSpan.FromSeconds(5)).Should().BeTrue();
            IdleTable(Other("again.db")).Idle.Should().BeTrue("once the drain finished, idle entries are accepted again");
        }

        // Review C1-8-2: the lane is chosen before the drain runs. A drain queued as unchanged whose
        // content words moved since then hands the unchanged lane to a new thread before it opens
        // storage, so the unchanged drains queued behind it are not held up.
        [OneFileFact]
        public void Drain_that_finds_moved_words_on_the_unchanged_lane_hands_the_lane_over()
        {
            using (var seed = new LiteDatabase(Connection(Lingering))) seed.GetCollection("docs").Insert(Row(1));
            var moved = IdleTable(Filename);
            var clean = IdleTable(Other("clean.db"));
            using var atDrain = new ManualResetEventSlim();
            using var leaveDrain = new ManualResetEventSlim();
            using var atStorage = new ManualResetEventSlim();
            using var leaveStorage = new ManualResetEventSlim();
            (string, bool) movedOn = default;
            SharedIdleTicker.TickerStage = (stage, table) =>
            {
                if (stage != "drain" || !ReferenceEquals(table, moved) || atDrain.IsSet) return;
                movedOn = Current();
                atDrain.Set();
                leaveDrain.Wait(TimeSpan.FromSeconds(20));
            };
            try
            {
                Expire();
                atDrain.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("both expired unchanged; the older drains first");
                movedOn.Should().Be(QuickLane);
                CommitElsewhere();
                SharedMemoryFinalClose.FinalCloseStage = stage =>
                {
                    if (stage != "opened" || atStorage.IsSet) return;
                    atStorage.Set();
                    leaveStorage.Wait(TimeSpan.FromSeconds(20));
                };
                leaveDrain.Set();
                atStorage.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the moved drain opened storage");
                SpinWait.SpinUntil(() => clean.Closed, TimeSpan.FromSeconds(3)).Should().BeTrue(
                    "the clean participant behind it drains while the checkpoint is held");
                using (var direct = new LiteDatabase(Other("clean.db"))) direct.GetCollection("docs").Count().Should().Be(0);
                moved.Closed.Should().BeFalse();
            }
            finally
            {
                leaveDrain.Set();
                leaveStorage.Set();
            }
            SpinWait.SpinUntil(() => moved.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
            SharedMemoryFinalClose.FinalCloseStage = null;
            SharedIdleTicker.TickerStage = null;
            LogEmpty.Should().BeTrue();
            using var db = new LiteDatabase(Filename);
            Docs(db).Should().Equal("1=saved", "2=peer");
        }

        // P15: the ninth participant becomes idle while the oldest's content words moved.
        [OneFileFact]
        public void Ninth_participant_queues_an_oldest_whose_content_words_moved()
        {
            using (var seed = new LiteDatabase(Connection(Lingering))) seed.GetCollection("docs").Insert(Row(1));
            var oldest = IdleTable(Filename);
            // From S3b a participant whose words moved leaves at the next tick. Hold the ticker at
            // the oldest's evaluation so the cap, not the tick, is what makes it leave.
            using var tick = new SharedLingerTickHold(oldest);
            CommitElsewhere();
            for (var i = 1; i < SharedIdleTicker.Cap; i++) IdleTable(Other("db" + i + ".db"));
            oldest.Idle.Should().BeTrue();
            using var held = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            (string, bool) heldOn = default;
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                if (stage != "begin" || held.IsSet) return;
                heldOn = Current();
                held.Set();
                resume.Wait(TimeSpan.FromSeconds(10));
            };
            Task<SharedMemoryReaderTable> ninth = null;
            try
            {
                ninth = Task.Run(() => IdleTable(Other("db" + SharedIdleTicker.Cap + ".db")));
                held.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("the oldest's final close started");
                ninth.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("the disposing thread does not wait for the oldest's final close");
                oldest.Closed.Should().BeFalse();
            }
            finally { resume.Set(); }
            SpinWait.SpinUntil(() => oldest.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
            SharedMemoryFinalClose.FinalCloseStage = null;
            heldOn.Should().Be(SlowLane);
            ninth.Result.Idle.Should().BeTrue();
            LogEmpty.Should().BeTrue();
            using var db = new LiteDatabase(Filename);
            Docs(db).Should().Equal("1=saved", "2=peer");
        }
    }
}
#endif
