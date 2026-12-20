using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Direct;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    // AS2-INPROC-04/05/06: Direct facade release must not hold the host lifecycle monitor
    // across owner rollback, must elect the final closer after every reserved cleanup, and
    // must release a facade's reference exactly once even when the releasing thread is
    // interrupted at a monitor entry.
    [Collection("DirectProcessHost")]
    public class DirectHostReleaseReentry_Tests : IDisposable
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-direct-release-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");

        public DirectHostReleaseReentry_Tests() => Directory.CreateDirectory(_directory);

        public void Dispose()
        {
            try { Directory.Delete(_directory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static BsonDocument Row(int id, int size = 0) => new BsonDocument { ["_id"] = id, ["v"] = new string('a', size) };

        private static object Lifecycle(LiteEngine engine)
        {
            var host = typeof(LiteEngine).GetField("_host", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
            host.Should().NotBeNull("the facade must be attached to a Direct host");
            return typeof(DirectProcessHost).GetField("_lifecycle", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(host);
        }

        private static Thread Start(Action action, Action<Exception> failed)
        {
            var thread = new Thread(() =>
            {
                try { action(); }
                catch (Exception error) { failed(error); }
            }) { IsBackground = true };
            thread.Start();
            return thread;
        }

        private static void BlockedInWait(Thread thread) =>
            SpinWait.SpinUntil(() => thread.ThreadState.HasFlag(ThreadState.WaitSleepJoin), Bound).Should().BeTrue();

        [Fact]
        public void Sibling_disposed_inside_rollback_log_callback_still_runs_final_checkpoint()
        {
            var log = new CallbackStream();
            var settings = new EngineSettings { Filename = Filename, LogStream = log };
            var first = new LiteEngine(settings);
            var sibling = new LiteEngine(settings);
            var db = new LiteDatabase(first);
            var rows = db.GetCollection("rows");
            rows.Insert(Row(0));
            db.BeginTrans().Should().BeTrue();
            rows.Insert(Row(1, 20000));
            var nested = false;
            log.OnWrite = () =>
            {
                sibling.Dispose();
                nested = true;
            };

            // First's rollback writes returned pages to the log; its callback disposes the
            // only sibling. The final checkpoint must still run once the outer cleanup ends.
            db.Dispose();
            sibling.Dispose();

            nested.Should().BeTrue("the sibling must be disposed from inside the rollback write");
            log.Length.Should().Be(0, "the final close must checkpoint the caller WAL");
            using var cold = new LiteDatabase(Filename);
            cold.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 0 });
        }

        [Fact]
        public void Rollback_waiting_for_header_does_not_deadlock_a_log_callback_disposing_a_sibling()
        {
            var log = new CallbackStream();
            var settings = new EngineSettings { Filename = Filename, LogStream = log };
            var first = new LiteEngine(settings);
            var writer = new LiteEngine(settings);
            var idle = new LiteEngine(settings);
            var db = new LiteDatabase(first);
            var other = new LiteDatabase(writer);
            using var ready = new ManualResetEventSlim();
            using var callback = new ManualResetEventSlim();
            using var cleanup = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            Exception failure = null;
            first.GetMonitor().BeforeOwnerTransactionCleanup = _ => cleanup.Set();

            var disposer = Start(() =>
            {
                db.BeginTrans().Should().BeTrue();
                db.GetCollection("rows").Insert(Row(1, 20000));
                ready.Set();
                callback.Wait(Bound).Should().BeTrue();
                db.Dispose();
            }, e => failure = e);
            ready.Wait(Bound).Should().BeTrue();
            log.OnWrite = () =>
            {
                // The writer holds the header here; the disposer's rollback waits for it.
                callback.Set();
                go.Wait(Bound).Should().BeTrue();
                idle.Dispose();
            };
            var inserter = Start(() => other.GetCollection("other").Insert(Row(2, 20000)), e => failure = e);
            cleanup.Wait(Bound).Should().BeTrue();
            BlockedInWait(disposer);
            go.Set();

            inserter.Join(Bound).Should().BeTrue("the writer's callback must be able to dispose a sibling");
            disposer.Join(Bound).Should().BeTrue("the disposer's rollback must finish once the writer releases the header");
            failure.Should().BeNull();
            other.Dispose();
            using var cold = new LiteDatabase(Filename);
            cold.GetCollection("other").Count().Should().Be(1);
            cold.GetCollection("rows").Count().Should().Be(0);
        }

        [Fact]
        public void Interrupted_release_before_admission_is_retryable_and_counts_once()
        {
            var first = new LiteEngine(Filename);
            var second = new LiteEngine(Filename);
            var lifecycle = Lifecycle(second);
            Exception unexpected = null;
            var interrupted = false;
            Thread releasing;
            lock (lifecycle)
            {
                releasing = Start(() =>
                {
                    try { second.Dispose(); }
                    catch (ThreadInterruptedException) { interrupted = true; }
                }, e => unexpected = e);
                BlockedInWait(releasing);
                releasing.Interrupt();
                releasing.Join(Bound).Should().BeTrue();
            }
            interrupted.Should().BeTrue("the release must be interrupted while waiting for the host");
            unexpected.Should().BeNull();

            // The retry must release the facade's reference; the remaining facade is then sole.
            second.Dispose();
            using (var db = new LiteDatabase(first))
            {
                db.GetCollection("rows").Insert(Row(1));
                db.Checkpoint();
            }
            using var cold = new LiteDatabase(Filename);
            cold.Checkpoint();
            cold.GetCollection("rows").Count().Should().Be(1);
        }

        [Fact]
        public void Interrupted_release_after_owner_cleanup_still_releases_the_reference()
        {
            var first = new LiteEngine(Filename);
            var second = new LiteEngine(Filename);
            var db = new LiteDatabase(first);
            db.GetCollection("rows").Insert(Row(0));
            var lifecycle = Lifecycle(first);
            using var entered = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            first.GetMonitor().BeforeOwnerTransactionCleanup = _ =>
            {
                entered.Set();
                resume.Wait(Bound).Should().BeTrue();
            };
            Exception unexpected = null;
            var interrupted = false;
            var releasing = Start(() =>
            {
                db.BeginTrans().Should().BeTrue();
                db.GetCollection("rows").Insert(Row(1, 20000));
                try { db.Dispose(); }
                catch (ThreadInterruptedException) { interrupted = true; }
                try { Thread.Sleep(0); }
                catch (ThreadInterruptedException) { interrupted = true; }
            }, e => unexpected = e);
            entered.Wait(Bound).Should().BeTrue();

            // Owner cleanup must not hold the lifecycle monitor; hold it here so the release
            // blocks when it completes, then interrupt that wait.
            using var completing = new ManualResetEventSlim();
            using var observed = new ManualResetEventSlim();
            // Match the releasing thread, not the file name: the host's canonical path can differ
            // from Filename (macOS /var -> /private/var).
            DirectProcessHost.BeforeReleaseCompletion = _ => { if (Thread.CurrentThread == releasing) completing.Set(); };
            DirectProcessHost.MonitorEntryInterrupted = () => { if (Thread.CurrentThread == releasing) observed.Set(); };
            var taken = false;
            try
            {
                Monitor.TryEnter(lifecycle, Bound, ref taken);
                taken.Should().BeTrue("owner rollback must run without the host lifecycle monitor");
                resume.Set();
                // The cleanup has returned once the release completion starts; the next wait on
                // that thread is the lifecycle monitor this test holds.
                completing.Wait(Bound).Should().BeTrue();
                BlockedInWait(releasing);
                releasing.Interrupt();
#if !NETFRAMEWORK
                // Keep the monitor until the interrupt has hit the lifecycle wait.
                observed.Wait(Bound).Should().BeTrue("the interrupt must reach the lifecycle wait");
#endif
                // .NET Framework did not deliver the interrupt to the thread blocked entering the
                // monitor within the bound (hosted net481, run 50661500283), so there it can stay
                // pending until the thread next blocks. Either way the release must complete and
                // the caller must observe the interrupt, which the assertions below check.
            }
            finally
            {
                if (taken) Monitor.Exit(lifecycle);
                DirectProcessHost.BeforeReleaseCompletion = null;
                DirectProcessHost.MonitorEntryInterrupted = null;
            }
            releasing.Join(Bound).Should().BeTrue();
            unexpected.Should().BeNull();
            interrupted.Should().BeTrue("the interrupt must still be observed by the caller");

            using (var sole = new LiteDatabase(second))
            {
                sole.Checkpoint();
                sole.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 0 });
            }
            using var cold = new LiteDatabase(Filename);
            cold.Checkpoint();
        }

        private sealed class CallbackStream : MemoryStream
        {
            public Action OnWrite;

            public override void Write(byte[] buffer, int offset, int count)
            {
                Interlocked.Exchange(ref OnWrite, null)?.Invoke();
                base.Write(buffer, offset, count);
            }
        }
    }
}
