using System;
using System.IO;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    public class SharedWriterWatchdog_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "writer-watchdog-" + Guid.NewGuid().ToString("N"));

        public SharedWriterWatchdog_Tests() => Directory.CreateDirectory(_directory);

        private LiteDatabase Open() => new LiteDatabase(new ConnectionString
        {
            SharedOneFile = false, Filename = Path.Combine(_directory, "test.db"), Connection = ConnectionType.Shared
        });

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id };

        // These tests measure the watchdog on a ManualClock: time passes only where a test advances
        // it, at an event of the worker, so a loaded runner's slow I/O or scheduling cannot expire a
        // window early or late. Only polls (and the Dispose bound) stay on real time.

        /// <summary>
        /// Advance <paramref name="clock"/> once <paramref name="reached"/> holds. The real-time bound
        /// only ends a broken run: without it, a worker that never reaches the state would never expire.
        /// </summary>
        private static void AdvanceWhen(Func<bool> reached, ManualClock clock, TimeSpan by)
        {
            var thread = new Thread(() =>
            {
                SpinWait.SpinUntil(reached, TimeSpan.FromSeconds(60));
                clock.Advance(by);
            }) { IsBackground = true, Name = "ManualClock advance" };
            thread.Start();
        }

        [Fact]
        public void Worker_waiting_for_writer_ownership_fails_with_owner_evidence()
        {
            using var db = Open();
            db.GetCollection("docs").Insert(Row(1));
            // This thread keeps the writer ownership: the worker's write waits for it.
            db.BeginTrans().Should().BeTrue();
            var owner = Environment.CurrentManagedThreadId;
            var engine = SharedWriterWatchdog.Field<ILiteEngine>(db, "_engine");
            var clock = new ManualClock();
            // The window runs out only once the worker waits for the writer, after its readiness step.
            AdvanceWhen(() => SharedWriterWatchdog.Field<int>(engine, "_mutexWaiters") > 0, clock, TimeSpan.FromSeconds(2));

            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                w.Step("entering insert");
                db.GetCollection("docs").Insert(Row(2));
            }, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(50), clock);

            outcome.Completed.Should().BeFalse();
            outcome.EndedAfterDispose.Should().BeTrue("disposing the owner ends its ownership");
            outcome.Evidence.Should().Contain(": step entering insert. Timeline:", "the worker reached the write before the window ran out")
                .And.Contain("no progress for")
                .And.Contain($"owner=T{owner} ").And.Contain("(the test thread)")
                .And.Contain("transactionRunning=True").And.Contain($"transactionThread=T{owner}")
                .And.Contain("gate=0").And.Contain("mutexWaiters=1")
                .And.Contain(SharedWriterWatchdog.IsWindows ? "native mutex: HELD" : "native mutex: not probed");
#if NETFRAMEWORK
            // Stack capture is best effort; when it returned a stack, it shows where the worker waits.
            var stack = outcome.Evidence.Substring(outcome.Evidence.IndexOf("Worker stack: ", StringComparison.Ordinal));
            if (!stack.StartsWith("Worker stack: timed out") && !stack.StartsWith("Worker stack: unavailable"))
                stack.Should().Contain("SharedMutexOwner.Enter", "the worker's stack shows where it waits");
#endif
        }

        [Fact]
        public void Manual_clock_run_ends_at_its_real_time_limit_when_the_worker_blocks_before_advancing()
        {
            using var db = Open();
            db.GetCollection("docs").Insert(Row(1));
            // This thread keeps the writer ownership: the worker's write waits for it, before any advance.
            db.BeginTrans().Should().BeTrue();
            var clock = new ManualClock(TimeSpan.FromMilliseconds(500));

            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                db.GetCollection("docs").Insert(Row(2));
                clock.Advance(TimeSpan.FromSeconds(1));
            }, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(50), clock);

            outcome.Completed.Should().BeFalse();
            outcome.EndedAfterDispose.Should().BeTrue("disposing the owner ends its ownership");
            outcome.Elapsed.Should().Be(TimeSpan.Zero, "the worker never advanced the clock");
            outcome.Evidence.Should().Contain("real-time limit 500 ms of a manual-clock run reached; the clock stands at 0 ms")
                .And.Contain("Last completed step at 0 ms: start").And.Contain("transactionRunning=True");
        }

        [Fact]
        public void Progressing_worker_may_exceed_one_stall_window()
        {
            using var db = Open();
            var clock = new ManualClock();
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                for (var step = 0; step < 8; step++)
                {
                    clock.Advance(TimeSpan.FromMilliseconds(300));
                    w.Step("worked " + step);
                }
            }, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(50), clock);

            outcome.Completed.Should().BeTrue(outcome.Evidence);
            outcome.Elapsed.Should().Be(TimeSpan.FromMilliseconds(2400));
            outcome.Evidence.Should().BeEmpty();
        }

        [Fact]
        public void Ownership_events_are_recorded_but_do_not_renew_the_window()
        {
            using var db = Open();
            var clock = new ManualClock();
            // Each write opens its core, closes it and releases the mutex, then 400 ms pass: a stream
            // of ownership events, but no completed step. The window runs out after the third write;
            // the second one waited for the first one's release, so all three kinds are recorded by then.
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                // Ends once the watchdog disposed the connection.
                for (var id = 1; ; id++)
                {
                    db.GetCollection("docs").Insert(Row(id));
                    clock.Advance(TimeSpan.FromMilliseconds(400));
                }
            }, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(50), clock);

            outcome.Completed.Should().BeFalse("only completed steps of the worker renew the window");
            outcome.EndedAfterDispose.Should().BeTrue();
            outcome.Evidence.Should().Contain("no progress for").And.Contain("Last completed step at 0 ms: start")
                .And.Contain("owner core opened").And.Contain("owner core closed").And.Contain("owner released native mutex");
        }

        [Fact]
        public void Steps_from_other_threads_do_not_renew_the_window()
        {
            using var db = Open();
            var clock = new ManualClock();
            // Only the completion checks the window: a renewal by the peer's second step, made after
            // the window ran out, would let the worker complete.
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                void Peer()
                {
                    var peer = new Thread(() => w.Step("foreign"));
                    peer.Start();
                    peer.Join();
                }
                Peer();
                clock.Advance(TimeSpan.FromSeconds(1));
                Peer();
            }, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), NoPoll, clock);

            outcome.Completed.Should().BeFalse();
            outcome.Evidence.Should().Contain("no progress for 1000 ms before the worker's completion").And.Contain("step foreign");
        }

        [Fact]
        public void Owner_dispose_blocked_by_the_stalled_worker_still_returns_the_evidence()
        {
            using var db = Open();
            var engine = (SharedEngine)SharedWriterWatchdog.Field<ILiteEngine>(db, "_engine");
            using var stalled = new ManualResetEventSlim(false);
            using var entered = new ManualResetEventSlim(false);
            var clock = new ManualClock();
            // The worker stalls inside the connection's _useLock, which Dispose also takes; the window
            // runs out only once it is there.
            engine.BeforeCountingUser = () => { entered.Set(); clock.Advance(TimeSpan.FromMilliseconds(500)); stalled.Wait(); };
            // Bounds the test even if the watchdog waited for that Dispose.
            var releasedByTimer = 0;
            using var release = new Timer(_ => { Interlocked.Exchange(ref releasedByTimer, 1); stalled.Set(); }, null, 20000, Timeout.Infinite);
            SharedWriterWatchdog.Outcome outcome = null;
            var ended = false;
            try
            {
                outcome = SharedWriterWatchdog.Run(db, w => db.GetCollection("docs").Insert(Row(1)),
                    TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(50), clock);
                var returnedWhileStalled = Volatile.Read(ref releasedByTimer) == 0;

                entered.IsSet.Should().BeTrue("the worker reached the locked section");
                returnedWhileStalled.Should().BeTrue("the watchdog must not wait on the blocked Dispose");
                outcome.Completed.Should().BeFalse();
                outcome.EndedAfterDispose.Should().BeFalse();
                outcome.Evidence.Should().Contain("no progress for").And.Contain("Owner dispose did not return")
                    .And.Contain("(read without its lock)").And.Contain("owner core opened");
            }
            finally
            {
                stalled.Set();
                engine.BeforeCountingUser = null;
                // Let the released worker and the pending Dispose finish before the directory is removed.
                SpinWait.SpinUntil(() => SharedWriterWatchdog.Field<int>(engine, "_disposed") != 0 &&
                    SharedWriterWatchdog.Field<object>(engine, "_engine") == null && !engine.MutexOwner.IsHeld,
                    TimeSpan.FromSeconds(30));
                // That state is reached before Dispose returns: it still checkpoints the WAL and
                // retires reader and coordination files. Wait for both threads to return.
                ended = (outcome?.Worker?.Join(TimeSpan.FromSeconds(30)) ?? true) &&
                    (outcome?.Disposer?.Join(TimeSpan.FromSeconds(30)) ?? true);
            }
            ended.Should().BeTrue("the released worker and the owner's Dispose return before the directory is removed");
        }

        // A poll interval longer than the action: only the checks at a step and at the worker's
        // completion can see these deadlines, as when a poll falls just before the expiry.
        private static readonly TimeSpan NoPoll = TimeSpan.FromSeconds(30);

        // This test and the next one stay on real time, so the real clock is covered too: load only
        // lengthens the sleeps, and both need a gap longer than the window.
        [Fact]
        public void Completion_after_the_window_fails_although_no_poll_saw_it()
        {
            using var db = Open();
            var outcome = SharedWriterWatchdog.Run(db, w => Thread.Sleep(700),
                TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(60), NoPoll);

            outcome.Completed.Should().BeFalse("the action took longer than the window without a step");
            outcome.Evidence.Should().Contain("before the worker's completion");
        }

        [Fact]
        public void Late_step_keeps_the_expired_window()
        {
            using var db = Open();
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                Thread.Sleep(700);
                w.Step("late");
                Thread.Sleep(100);
                w.Step("prompt");
            }, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(60), NoPoll);

            outcome.Completed.Should().BeFalse("a step that renews an already expired window does not erase the stall");
            outcome.Evidence.Should().Contain("before step 'step late'");
        }

        [Fact]
        public void Expiry_latched_by_a_late_step_ends_the_run_at_the_next_poll()
        {
            using var db = Open();
            db.GetCollection("docs").Insert(Row(1));
            var clock = new ManualClock();
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                // A poll waits on the watchdog's lock while the time passes and the late step latches,
                // so no poll sees the expired window before that step.
                lock (SharedWriterWatchdog.Field<object>(w, "_sync"))
                {
                    clock.Advance(TimeSpan.FromMilliseconds(700));
                    w.Step("late");
                }
                // Ends once the watchdog disposed the connection; timely steps keep the window fresh.
                // Were the latched expiry not applied, these steps would run on until the cap.
                while (true)
                {
                    Thread.Sleep(100);
                    db.GetCollection("docs").Count();
                    clock.Advance(TimeSpan.FromMilliseconds(100));
                    w.Step("timely");
                }
            }, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(2), clock);

            outcome.Completed.Should().BeFalse();
            outcome.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20), "the poll applies the latched expiry, not the cap");
            outcome.Evidence.Should().Contain("Watchdog: no progress for 700 ms before step 'step late'").And.NotContain("overall cap");
        }

        [Fact]
        public void Completion_after_the_cap_fails_although_no_poll_saw_it()
        {
            using var db = Open();
            var clock = new ManualClock();
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                for (var step = 0; step < 6; step++)
                {
                    clock.Advance(TimeSpan.FromMilliseconds(150));
                    w.Step("step " + step);
                }
            }, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(700), NoPoll, clock);

            outcome.Completed.Should().BeFalse();
            outcome.Evidence.Should().Contain("overall cap 1 s reached by step 'step step 4'");
        }

        [Fact]
        public void Timely_steps_still_pass_without_polls()
        {
            using var db = Open();
            var clock = new ManualClock();
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                for (var step = 0; step < 5; step++)
                {
                    clock.Advance(TimeSpan.FromMilliseconds(200));
                    w.Step("step " + step);
                }
            }, TimeSpan.FromMilliseconds(1000), TimeSpan.FromSeconds(60), NoPoll, clock);

            outcome.Completed.Should().BeTrue(outcome.Evidence);
        }

        [Fact]
        public void Overall_cap_bounds_even_progressing_work()
        {
            using var db = Open();
            db.GetCollection("docs").Insert(Row(1));
            var clock = new ManualClock();
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                // Ends once the watchdog disposed the connection. Every 300 ms a step renews the
                // 1 s window; the cap runs out after the fifth one.
                while (true)
                {
                    db.GetCollection("docs").Count();
                    w.Step("counted");
                    clock.Advance(TimeSpan.FromMilliseconds(300));
                }
            }, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1500), TimeSpan.FromMilliseconds(50), clock);

            outcome.Completed.Should().BeFalse();
            outcome.EndedAfterDispose.Should().BeTrue();
            outcome.Error.Should().NotBeNull("the disposed connection refuses the next call");
            outcome.Evidence.Should().Contain("overall cap").And.Contain("step counted");
        }

        [Fact]
        public void Mutex_probe_keeps_the_abandoned_owner_notification()
        {
            using var mutex = new Mutex(false);
            WaitHandle exited = null;
            var owner = new Thread(() =>
            {
                mutex.WaitOne();
                if (SharedWriterWatchdog.IsWindows) exited = OsThreadExit.OfCurrentThread();
            });
            owner.Start();
            owner.Join();
            // Join returns once the managed thread is done; Windows abandons the mutex only when the OS
            // thread terminates, which signals its handle afterwards.
            using (exited) exited?.WaitOne(TimeSpan.FromSeconds(60)).Should().BeTrue("the owner's OS thread terminated");

            SharedWriterDiagnostics.Probe(mutex).Should().NotContain("HELD");
            // The next waiter must still learn that the previous owner exited without releasing.
            Action next = () => mutex.WaitOne(TimeSpan.FromSeconds(5));
            next.Should().Throw<AbandonedMutexException>();
            mutex.ReleaseMutex();
        }

#if NETFRAMEWORK
        [Fact]
        public void Timed_out_stack_capture_resumes_the_thread_before_returning()
        {
            using var stop = new ManualResetEventSlim(false);
            var target = new Thread(() => stop.Wait()) { IsBackground = true };
            target.Start();
            SpinWait.SpinUntil(() => (target.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(10));
            // Simulates a stack walk that does not finish while the target is suspended.
            SharedWriterDiagnostics.AfterSuspend = () => Thread.Sleep(3000);
            try
            {
                var stack = SharedWriterDiagnostics.StackOf(target, TimeSpan.FromMilliseconds(500));

                stack.Should().StartWith("timed out");
                (target.ThreadState & (ThreadState.Suspended | ThreadState.SuspendRequested)).Should()
                    .Be((ThreadState)0, "the capture resumed the thread before returning");
                stop.Set();
                target.Join(TimeSpan.FromSeconds(2)).Should().BeTrue("the resumed thread runs on at once");
            }
            finally
            {
                SharedWriterDiagnostics.AfterSuspend = null;
                stop.Set();
            }
        }

#endif
        public void Dispose() => WindowsFileRelease.DeleteDirectory(_directory);

        /// <summary>A Windows thread's handle, signaled once the OS thread terminated.</summary>
        private sealed class OsThreadExit : WaitHandle
        {
            private const uint Synchronize = 0x00100000;

            private OsThreadExit(IntPtr handle) => this.SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(handle, ownsHandle: true);

            public static OsThreadExit OfCurrentThread() => new OsThreadExit(OpenThread(Synchronize, false, GetCurrentThreadId()));

            [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
            private static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);

            [System.Runtime.InteropServices.DllImport("kernel32.dll")]
            private static extern uint GetCurrentThreadId();
        }
    }
}
