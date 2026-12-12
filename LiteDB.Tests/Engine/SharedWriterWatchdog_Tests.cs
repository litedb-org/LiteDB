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
            Filename = Path.Combine(_directory, "test.db"), Connection = ConnectionType.Shared
        });

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id };

        [Fact]
        public void Worker_waiting_for_writer_ownership_fails_with_owner_evidence()
        {
            using var db = Open();
            db.GetCollection("docs").Insert(Row(1));
            // This thread keeps the writer ownership: the worker's write waits for it.
            db.BeginTrans().Should().BeTrue();
            var owner = Environment.CurrentManagedThreadId;

            // The readiness step renews the window right before the write, so a slowly scheduled
            // worker is not mistaken for one waiting on the writer; the window then covers only the wait.
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                w.Step("entering insert");
                db.GetCollection("docs").Insert(Row(2));
            }, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30));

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
        public void Progressing_worker_may_exceed_one_stall_window()
        {
            using var db = Open();
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                for (var step = 0; step < 8; step++)
                {
                    Thread.Sleep(300);
                    w.Step("slept " + step);
                }
            }, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));

            outcome.Completed.Should().BeTrue(outcome.Evidence);
            outcome.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(1));
            outcome.Evidence.Should().BeEmpty();
        }

        [Fact]
        public void Ownership_events_are_recorded_but_do_not_renew_the_window()
        {
            using var db = Open();
            var engine = (SharedEngine)SharedWriterWatchdog.Field<ILiteEngine>(db, "_engine");
            // Each write opens its core, then waits here, then closes it and releases the mutex:
            // a stream of ownership events, but no completed step for longer than the window.
            engine.BeforeCountingUser = () => Thread.Sleep(400);
            try
            {
                var outcome = SharedWriterWatchdog.Run(db, w =>
                {
                    for (var id = 1; id <= 6; id++) db.GetCollection("docs").Insert(Row(id));
                }, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));

                outcome.Completed.Should().BeFalse("only completed steps of the worker renew the window");
                outcome.EndedAfterDispose.Should().BeTrue();
                outcome.Evidence.Should().Contain("no progress for").And.Contain("Last completed step at 0 ms: start")
                    .And.Contain("owner core opened").And.Contain("owner core closed").And.Contain("owner released native mutex");
            }
            finally { engine.BeforeCountingUser = null; }
        }

        [Fact]
        public void Steps_from_other_threads_do_not_renew_the_window()
        {
            using var db = Open();
            SharedWriterWatchdog watchdog = null;
            using var peer = new Timer(_ => watchdog?.Step("foreign"), null, 0, 100);
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                watchdog = w;
                Thread.Sleep(3000);
            }, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));

            outcome.Completed.Should().BeFalse();
            outcome.Evidence.Should().Contain("no progress for").And.Contain("step foreign");
        }

        [Fact]
        public void Owner_dispose_blocked_by_the_stalled_worker_still_returns_the_evidence()
        {
            using var db = Open();
            var engine = (SharedEngine)SharedWriterWatchdog.Field<ILiteEngine>(db, "_engine");
            using var stalled = new ManualResetEventSlim(false);
            using var entered = new ManualResetEventSlim(false);
            // The worker stalls inside the connection's _useLock, which Dispose also takes.
            engine.BeforeCountingUser = () => { entered.Set(); stalled.Wait(); };
            // Bounds the test even if the watchdog waited for that Dispose.
            using var release = new Timer(_ => stalled.Set(), null, 20000, Timeout.Infinite);
            SharedWriterWatchdog.Outcome outcome = null;
            var ended = false;
            try
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                outcome = SharedWriterWatchdog.Run(db, w => db.GetCollection("docs").Insert(Row(1)),
                    TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(30));
                elapsed.Stop();

                entered.IsSet.Should().BeTrue("the worker reached the locked section");
                elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15), "the watchdog must not wait on the blocked Dispose");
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
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                // Latched before the first poll at 2 s; the timely steps after it keep the window fresh.
                Thread.Sleep(700);
                w.Step("late");
                while (true)
                {
                    Thread.Sleep(100);
                    db.GetCollection("docs").Count();
                    w.Step("timely");
                }
            }, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(2));

            outcome.Completed.Should().BeFalse();
            outcome.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the poll applies the latched expiry, not the cap");
            outcome.Evidence.Should().Contain("before step 'step late'").And.NotContain("overall cap");
        }

        [Fact]
        public void Completion_after_the_cap_fails_although_no_poll_saw_it()
        {
            using var db = Open();
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                for (var step = 0; step < 6; step++)
                {
                    Thread.Sleep(150);
                    w.Step("step " + step);
                }
            }, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(700), NoPoll);

            outcome.Completed.Should().BeFalse();
            outcome.Evidence.Should().Contain("overall cap");
        }

        [Fact]
        public void Timely_steps_still_pass_without_polls()
        {
            using var db = Open();
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                for (var step = 0; step < 5; step++)
                {
                    Thread.Sleep(200);
                    w.Step("step " + step);
                }
            }, TimeSpan.FromMilliseconds(1000), TimeSpan.FromSeconds(60), NoPoll);

            outcome.Completed.Should().BeTrue(outcome.Evidence);
        }

        [Fact]
        public void Overall_cap_bounds_even_progressing_work()
        {
            using var db = Open();
            db.GetCollection("docs").Insert(Row(1));
            var outcome = SharedWriterWatchdog.Run(db, w =>
            {
                // Ends once the watchdog disposed the connection.
                while (true)
                {
                    db.GetCollection("docs").Count();
                    w.Step("counted");
                    Thread.Sleep(50);
                }
            }, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1500));

            outcome.Completed.Should().BeFalse();
            outcome.EndedAfterDispose.Should().BeTrue();
            outcome.Error.Should().NotBeNull("the disposed connection refuses the next call");
            outcome.Evidence.Should().Contain("overall cap").And.Contain("step counted");
        }

        [Fact]
        public void Mutex_probe_keeps_the_abandoned_owner_notification()
        {
            using var mutex = new Mutex(false);
            var owner = new Thread(() => mutex.WaitOne());
            owner.Start();
            owner.Join();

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
    }
}
