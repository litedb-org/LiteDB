using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// The lease-file Shared path (the only one on .NET Framework and x86). Its pins hold no
    /// participant reference, so an ordinary Dispose already waited for their close. A Dispose from
    /// inside one of the connection's own calls leaves the live pin's close (engine, reader leases,
    /// native admission) to its holder thread; the outermost call returns only after it finished.
    /// </summary>
    public class SharedDisposeCompletion_Tests : IDisposable
    {
        // Canonical, as the engine names its mutexes after the canonical path (macOS: /var -> /private/var);
        // tests that hold the writer mutex by name must use the same name.
        private readonly string _directory = Path.Combine(LiteDB.Client.Shared.DatabaseFileIdentity.CanonicalPath(Path.GetTempPath()), "litedb-dispose-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");

        public SharedDisposeCompletion_Tests()
        {
            Directory.CreateDirectory(_directory);
            using var seed = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Direct });
            seed.GetCollection("docs").Insert(Enumerable.Range(1, 400).Select(Row));
        }

        public void Dispose() => WindowsFileRelease.DeleteDirectory(_directory);

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["payload"] = new string('x', 512) };

        private string DirectOpen()
        {
            try
            {
                using var direct = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Direct });
                direct.GetCollection("docs").Count().Should().Be(400);
                direct.GetCollection("admitted").FindAll().Select(doc => doc["_id"].AsInt32).Should().Equal(1000);
                return null;
            }
            catch (Exception error) { return error.GetType().Name + ": " + error.Message; }
        }

        // A lease-file pin that ended on its own (idle) runs its release on its holder thread; Dispose run there
        // (here from the release observer, outside any teardown frame) skips that holder instead of waiting for itself.
        [Fact]
        public void Lease_file_dispose_on_the_releasing_holder_thread_does_not_wait_for_itself()
        {
            var engine = new SharedEngine(new EngineSettings { Filename = Filename, SharedOneFile = false });
            TimeSpan? onHolder = null;
            Exception failure = null;
            LiteDB.Client.Shared.SharedOwnershipEvents.Releasing = _ =>
            {
                if (onHolder.HasValue || Thread.CurrentThread.Name != "LiteDB shared mutex holder") return;
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                try { engine.Dispose(); }
                catch (Exception error) { failure = error; }
                onHolder = elapsed.Elapsed;
            };
            try
            {
                var pinned = false;
                using (var result = engine.Query("docs", new Query()))
                {
                    result.Read().Should().BeTrue();
                    IEnumerable<BsonDocument> Input()
                    {
                        pinned = engine.Pin != null;
                        yield return Row(1000);
                    }
                    engine.Insert("admitted", Input(), BsonAutoId.Int32).Should().Be(1);
                }
                pinned.Should().BeTrue("the write ran under the streamed result's pin");
                // The pin ends on its idle limit; its holder releases and the observer disposes there.
                SpinWait.SpinUntil(() => onHolder.HasValue, TimeSpan.FromSeconds(30)).Should().BeTrue();
            }
            finally { LiteDB.Client.Shared.SharedOwnershipEvents.Releasing = null; }
            failure.Should().BeNull();
            onHolder.Value.Should().BeLessThan(TimeSpan.FromTicks(SharedEngine.DisposeCallWait.Ticks / 2), "the holder does not wait for its own release");
            WindowsFileRelease.Retry(() => { using var direct = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Direct }); });
        }

        // Lease-file path: an operation blocked waiting for the writer mutex on another thread is
        // ended by Dispose (ObjectDisposedException) instead of waiting for main forever. Waiting at
        // main or already at the turnstile (another process queued first), on the calling thread
        // (scoped) or on the connection's owner thread (a ReadTransform makes the call unscoped).
        [Theory]
        [InlineData("main", false)]
        [InlineData("main", true)]
        [InlineData("turn", false)]
        public void Lease_file_dispose_ends_an_operation_waiting_for_the_writer(string gate, bool transform)
        {
            var settings = new EngineSettings { Filename = Filename, SharedOneFile = false };
            if (transform) settings.ReadTransform = (_, value) => value;
            var engine = new SharedEngine(settings);
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                var name = SharedMutexNameFactory.Create(Filename, settings.SharedMutexNameStrategy);
                using var main = SharedMutexFactory.Create(gate == "turn" ? name + ".Turn" : name);
                try { main.WaitOne(TimeSpan.FromSeconds(30)); } catch (AbandonedMutexException) { }
                held.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                main.ReleaseMutex();
            }) { IsBackground = true };
            holder.Start();
            held.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            try
            {
                Exception insertError = null;
                var insert = Task.Run(() =>
                {
                    try { engine.Insert("admitted", new[] { Row(1000) }, BsonAutoId.Int32); }
                    catch (Exception e) { insertError = e; }
                });
                insert.Wait(500).Should().BeFalse("the insert waits for the writer mutex");
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                engine.Dispose();
                insert.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("Dispose ended the wait");
                elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
                insertError.Should().BeOfType<ObjectDisposedException>();
            }
            finally
            {
                release.Set();
                holder.Join(TimeSpan.FromSeconds(30));
            }
            using var direct = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Direct });
            direct.GetCollection("docs").Count().Should().Be(400);
            direct.GetCollection("admitted").Count().Should().Be(0, "the cancelled insert never ran");
        }

        // Collects DisposeCloseOverdue (id 3) events of the LiteDB.Shared source.
        private sealed class OverdueEvents : System.Diagnostics.Tracing.EventListener
        {
            private int _count;
            internal int Count => Volatile.Read(ref _count);
            protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
            {
                if (source.Name == "LiteDB.Shared") EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose);
            }
            protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
            {
                if (e.EventId == 3) Interlocked.Increment(ref _count);
            }
        }

        // Review round 2, N1: the disposer itself holds the connection's ownership gate (an open
        // explicit transaction) while another thread of the connection queues at that gate. The
        // queued thread must be ended at once: the gate opens only in Dispose's own cleanup, after
        // the wait for acquiring threads. Failed on 973ab0657 (10 s and a false overdue event).
        [Theory]
        [InlineData("insert")]
        [InlineData("query")]
        public void Lease_file_dispose_with_its_own_transaction_ends_a_thread_queued_behind_it(string operation)
        {
            using var events = new OverdueEvents();
            var engine = new SharedEngine(new EngineSettings { Filename = Filename, SharedOneFile = false });
            engine.BeginTrans().Should().BeTrue();
            engine.Insert("docs", new[] { Row(500) }, BsonAutoId.Int32);
            Exception queuedError = null;
            var queued = Task.Run(() =>
            {
                try
                {
                    if (operation == "insert") engine.Insert("other", new[] { Row(1000) }, BsonAutoId.Int32);
                    else { using var reader = engine.Query("docs", new Query()); while (reader.Read()) { } }
                }
                catch (Exception error) { queuedError = error; }
            });
            queued.Wait(500).Should().BeFalse("the call queues behind the open transaction");
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            engine.Dispose();
            elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3), "Dispose must not stall on a thread queued behind its own ownership");
            queued.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            queuedError.Should().BeOfType<ObjectDisposedException>();
            events.Count.Should().Be(0, "nothing was overdue");
            using var direct = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Direct });
            direct.GetCollection("docs").Count().Should().Be(400, "the open transaction was discarded");
            direct.GetCollection("other").Count().Should().Be(0);
        }

        // N1, second form: the gate holder is another thread's long admitted call. The queued thread
        // is ended while that call still runs, so Dispose's two bounds (acquiring, admitted calls)
        // never add up; Dispose waits only for the admitted call.
        [Fact]
        public void Lease_file_dispose_ends_a_thread_queued_behind_another_threads_running_call()
        {
            using var events = new OverdueEvents();
            var engine = new SharedEngine(new EngineSettings { Filename = Filename, SharedOneFile = false });
            using var inside = new ManualResetEventSlim();
            using var proceed = new ManualResetEventSlim();
            IEnumerable<BsonDocument> Slow()
            {
                inside.Set();
                proceed.Wait(TimeSpan.FromSeconds(30));
                yield return Row(2000);
            }
            var running = Task.Run(() => engine.Insert("slow", Slow(), BsonAutoId.Int32));
            inside.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            Exception queuedError = null;
            var queued = Task.Run(() =>
            {
                try { engine.Insert("other", new[] { Row(1000) }, BsonAutoId.Int32); }
                catch (Exception error) { queuedError = error; }
            });
            queued.Wait(500).Should().BeFalse("the call queues behind the running one");
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var disposing = Task.Run(engine.Dispose);
            queued.Wait(TimeSpan.FromSeconds(2)).Should().BeTrue("the queued call is ended while the running one still runs");
            queuedError.Should().BeOfType<ObjectDisposedException>();
            disposing.IsCompleted.Should().BeFalse("Dispose waits for the admitted call");
            proceed.Set();
            disposing.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
            running.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            running.Result.Should().Be(1, "the admitted call finished before the close");
            events.Count.Should().Be(0);
        }

        // Review round 2, R2a: a Dispose deferred to the outermost call, and a second Dispose on another
        // thread meanwhile: the second returns once that call has closed the connection, not after its bound.
        [Fact]
        public void A_second_dispose_waits_for_a_dispose_deferred_to_the_outermost_call()
        {
            var engine = new SharedEngine(new EngineSettings { Filename = Filename, SharedOneFile = false });
            using var deferred = new ManualResetEventSlim();
            using var finish = new ManualResetEventSlim();
            IEnumerable<BsonDocument> Input()
            {
                engine.Dispose();
                deferred.Set();
                finish.Wait(TimeSpan.FromSeconds(30));
                yield return Row(1000);
            }
            var call = Task.Run(() => engine.Insert("admitted", Input(), BsonAutoId.Int32));
            deferred.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            var second = Task.Run(engine.Dispose);
            second.Wait(500).Should().BeFalse("the deferred close has not run yet");
            finish.Set();
            call.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            var afterCall = System.Diagnostics.Stopwatch.StartNew();
            second.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            afterCall.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3), "the outermost call signals the close it completed");
            this.DirectOpen().Should().BeNull();
        }

        // Review round 2, R2b: a second Dispose from inside one of the connection's calls (a ReadTransform)
        // on another thread, while the first waits for that call: neither waits for the other.
        [Fact]
        public void A_second_dispose_from_inside_a_call_does_not_wait_for_the_first()
        {
            var settings = new EngineSettings { Filename = Filename, SharedOneFile = false };
            SharedEngine engine = null;
            using var inTransform = new ManualResetEventSlim();
            using var goOn = new ManualResetEventSlim();
            TimeSpan? second = null;
            settings.ReadTransform = (_, value) =>
            {
                if (!inTransform.IsSet)
                {
                    inTransform.Set();
                    goOn.Wait(TimeSpan.FromSeconds(20));
                    var elapsed = System.Diagnostics.Stopwatch.StartNew();
                    try { engine.Dispose(); } catch (ObjectDisposedException) { }
                    second = elapsed.Elapsed;
                }
                return value;
            };
            engine = new SharedEngine(settings);
            var reading = Task.Run(() =>
            {
                try { using var reader = engine.Query("docs", new Query()); while (reader.Read()) { } }
                catch (ObjectDisposedException) { }
            });
            inTransform.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
            var first = Task.Run(() => { var elapsed = System.Diagnostics.Stopwatch.StartNew(); engine.Dispose(); return elapsed.Elapsed; });
            Thread.Sleep(200);
            goOn.Set();
            first.Wait(TimeSpan.FromSeconds(40)).Should().BeTrue();
            reading.Wait(TimeSpan.FromSeconds(40)).Should().BeTrue();
            first.Result.Should().BeLessThan(TimeSpan.FromSeconds(5));
            second.Should().NotBeNull();
            second.Value.Should().BeLessThan(TimeSpan.FromSeconds(5), "inside its own call the second Dispose must not wait for the first");
        }

        // Review round 2, R2c: a cancellation that races a grant never throws while the wait owns the
        // gates. Free turnstile and main, already cancelled: the wait still takes both and returns.
        [Fact]
        public void A_granted_wait_is_never_cancelled_and_owns_main()
        {
            var name = "litedb-grant-" + Guid.NewGuid().ToString("N");
            using var main = SharedMutexFactory.Create(name);
            using var turn = SharedMutexFactory.Create(name + ".Turn");
            var turnstile = new SharedMutexTurnstile(turn);
            turnstile.WaitCancellable(main, () => true);
            main.ReleaseMutex();
            turnstile.HasWaiter().Should().BeFalse("the turnstile was given back");
            var other = Task.Run(() =>
            {
                var got = main.WaitOne(TimeSpan.FromSeconds(5));
                if (got) main.ReleaseMutex();
                return got;
            });
            other.Result.Should().BeTrue("main is free again, not leaked by a cancelled grant");
        }

        [Fact]
        public void Lease_file_dispose_inside_a_call_completes_when_the_outermost_call_returns()
        {
            var engine = new SharedEngine(new EngineSettings { Filename = Filename, SharedOneFile = false });
            using var reached = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            using var returned = new ManualResetEventSlim();
            engine.OwnershipStage = stage =>
            {
                if (stage != "before-tenure-close" || reached.IsSet) return;
                reached.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The pin's close was not resumed.");
            };
            string early = null;
            var pinned = false;
            try
            {
                var call = Task.Run(() =>
                {
                    // A streamed result keeps a pin on this thread; the insert runs inside it.
                    using var result = engine.Query("docs", new Query());
                    result.Read().Should().BeTrue();
                    IEnumerable<BsonDocument> Input()
                    {
                        pinned = engine.Pin != null;
                        engine.Dispose();
                        yield return Row(1000);
                    }
                    var inserted = engine.Insert("admitted", Input(), BsonAutoId.Int32);
                    // Phase 3 returned here while the holder still owned the engine, the leases and admission.
                    if (!resume.IsSet) early = this.DirectOpen() ?? "nothing failed";
                    returned.Set();
                    return inserted;
                });
                reached.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the forced pin starts its close on the holder");
                returned.Wait(TimeSpan.FromMilliseconds(500));
                resume.Set();
                call.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                call.Result.Should().Be(1);
            }
            finally { resume.Set(); }
            pinned.Should().BeTrue("Dispose ran under a live pin of its own thread");
            early.Should().BeNull("the outermost call must not return while the close it deferred is still running");
            this.DirectOpen().Should().BeNull("the outermost call returned, so the database is closed");
        }
    }
}
