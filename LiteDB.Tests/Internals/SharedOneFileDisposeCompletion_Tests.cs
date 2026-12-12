#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    /// <summary>
    /// The last Dispose returns only after the participant's final close has finished, also when
    /// a writer tenure of the connection ended on its own (another connection asked for the
    /// writer) and its holder thread is still releasing the participant reference it holds. The
    /// holder is stopped at "tenure-releasing": after the main mutex release, before the reference
    /// release, which runs the final close when it is the last one.
    /// </summary>
    [Collection("SharedOneFilePublication")]
    public class SharedOneFileDisposeCompletion_Tests
    {
        private static readonly TimeSpan Held = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

        // Stops the first tenure that reaches "tenure-releasing" until resumed; the action runs there first.
        internal sealed class ReleasingHold : IDisposable
        {
            internal readonly ManualResetEventSlim Reached = new ManualResetEventSlim();
            internal readonly ManualResetEventSlim Resume = new ManualResetEventSlim();
            internal Thread Holder;
            // The thread that ran the final close (its first stage).
            internal int FinalCloseThread;
            internal ReleasingHold(Action atHolder = null)
            {
                SharedMemoryFinalClose.FinalCloseStage = stage =>
                {
                    if (stage == "exclusive" && FinalCloseThread == 0) FinalCloseThread = Environment.CurrentManagedThreadId;
                    if (stage != "tenure-releasing" || Reached.IsSet) return;
                    Holder = Thread.CurrentThread;
                    Reached.Set();
                    atHolder?.Invoke();
                    // Never throw on the holder thread: a test that fails to resume lets the holder go after Long.
                    Resume.Wait(Long);
                };
            }
            public void Dispose()
            {
                Resume.Set();
                SharedMemoryFinalClose.FinalCloseStage = null;
            }
        }

        // The writer takes a tenure; a sibling's read ends it for the sibling, and its holder stops in the hook.
        internal static void EndWriterTenure(SharedEngine writer, SharedEngine sibling, ReleasingHold hold)
        {
            writer.Update("docs", new[] { Row(1, 1) }).Should().Be(1);
            writer.Pin.Should().NotBeNull("the write leaves the writer tenure in place");
            using (var db = new LiteDatabase(sibling, disposeOnClose: false))
                db.GetCollection("docs").FindById(1)["value"].AsInt32.Should().Be(1);
            hold.Reached.Wait(Long).Should().BeTrue("the sibling's request ends the writer's tenure");
            writer.Pin.Should().BeNull("the tenure ended on its own and is releasing on its holder thread");
        }

        // What the caller relies on once the last Dispose returned: the file is closed.
        private static string Observe(SharedOneFilePublicationFixture files, SharedMemoryReaderTable table, string observable)
        {
            var closed = table.Closed;
            try
            {
                if (observable == "direct-any")
                {
                    using var any = new LiteDatabase(new ConnectionString { Filename = files.Filename, Connection = ConnectionType.Direct });
                    any.GetCollection("docs").Count().Should().Be(160);
                    return closed ? null : "participant not closed";
                }
                if (observable == "direct")
                {
                    using var direct = new LiteDatabase(new ConnectionString { Filename = files.Filename, Connection = ConnectionType.Direct });
                    Verify(direct, 1);
                    return closed ? null : "participant not closed";
                }
                // The data file alone is complete, and no handle of this process is left on any file.
                foreach (var path in new[] { files.Filename, files.Log, SharedMemoryAuthority.PathFor(files.Filename) })
                    if (File.Exists(path))
                        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                var moved = files.Filename + ".moved";
                File.Move(files.Filename, moved);
                File.Exists(files.Log).Should().BeFalse("the final close checkpointed the log away");
                File.Delete(SharedMemoryAuthority.PathFor(files.Filename));
                using (var alone = new LiteDatabase(new ConnectionString { Filename = moved, Connection = ConnectionType.Direct }))
                    Verify(alone, 1);
                return closed ? null : "participant not closed";
            }
            catch (Exception error) { return "closed=" + closed + "; " + error.GetType().Name + ": " + error.Message; }
        }

        [OneFileTheory]
        [InlineData("direct")]
        [InlineData("files")]
        public void Last_dispose_returns_after_a_tenure_that_ended_on_its_own_has_released(string observable)
        {
            using var files = new SharedOneFilePublicationFixture();
            var sibling = new SharedEngine(files.Settings);
            var writer = new SharedEngine(files.Settings);
            var table = writer.MappedReaderTable;
            string early = null;
            var disposeThread = 0;
            int finalCloseThread;
            using (var hold = new ReleasingHold())
            {
                EndWriterTenure(writer, sibling, hold);
                sibling.Dispose();
                var disposing = Task.Run(() => { disposeThread = Environment.CurrentManagedThreadId; writer.Dispose(); });
                // Phase 3 returned here while the holder still held the participant's last reference.
                if (disposing.Wait(Held)) early = Observe(files, table, observable) ?? "nothing failed";
                hold.Resume.Set();
                disposing.Wait(Long).Should().BeTrue();
                disposing.GetAwaiter().GetResult();
                finalCloseThread = hold.FinalCloseThread;
            }
            // The last Dispose runs the final close itself (its errors are this caller's), not the holder.
            finalCloseThread.Should().Be(disposeThread);
            early.Should().BeNull("the last Dispose must not return while a tenure of its own still releases");
            Observe(files, table, observable).Should().BeNull("Dispose returned, so the database is closed");
        }

        // Past DisposeCallWait, Dispose returns without an error; the participant stays attached until the
        // holder finishes, which then runs the final close itself, and the next opens find every commit.
        [OneFileFact]
        public void Past_its_bound_dispose_returns_and_the_holder_completes_the_close()
        {
            using var files = new SharedOneFilePublicationFixture();
            var sibling = new SharedEngine(files.Settings);
            var writer = new SharedEngine(files.Settings);
            var table = writer.MappedReaderTable;
            using var events = new SharedEvents();
            using (var hold = new ReleasingHold())
            {
                EndWriterTenure(writer, sibling, hold);
                sibling.Dispose();
                var elapsed = Stopwatch.StartNew();
                writer.Dispose();
                elapsed.Elapsed.Should().BeGreaterThanOrEqualTo(SharedEngine.DisposeCallWait - TimeSpan.FromMilliseconds(50));
                elapsed.Elapsed.Should().BeLessThan(SharedEngine.DisposeCallWait + TimeSpan.FromSeconds(10));
                table.Closed.Should().BeFalse("the holder still holds the participant's last reference");
                // Visible in release builds: a LiteDB.Shared warning names the file.
                events.Overdue(files.Filename).Should().Be(1);
                Action direct = () => new LiteDatabase(new ConnectionString { Filename = files.Filename, Connection = ConnectionType.Direct }).Dispose();
                direct.Should().Throw<IOException>("the participant is still attached past the bound")
                    .Where(error => error.Message.Contains("this process") && !error.Message.Contains("another process"),
                        "the holder is this process, and the message says so");
            }
            SpinWait.SpinUntil(() => table.Closed, Long).Should().BeTrue("the holder runs the final close once resumed");
            using (var shared = new LiteDatabase(new SharedEngine(files.Settings), disposeOnClose: true)) Verify(shared, 1);
            using (var direct = new LiteDatabase(new ConnectionString { Filename = files.Filename, Connection = ConnectionType.Direct })) Verify(direct, 1);
        }

        // Dispose from inside one of the connection's own calls (an input sequence) leaves the close to
        // the outermost call: it returns only after the live pin's holder and the earlier tenure released.
        [OneFileFact]
        public void Dispose_inside_a_call_completes_when_the_outermost_call_returns()
        {
            using var files = new SharedOneFilePublicationFixture();
            var sibling = new SharedEngine(files.Settings);
            var writer = new SharedEngine(files.Settings);
            var table = writer.MappedReaderTable;
            string early = null;
            using (var hold = new ReleasingHold())
            {
                EndWriterTenure(writer, sibling, hold);
                sibling.Dispose();
                IEnumerable<BsonDocument> Input()
                {
                    writer.Pin.Should().NotBeNull("the insert runs under a new tenure of its own");
                    writer.Dispose();
                    yield return Row(1000, 1);
                }
                var insert = Task.Run(() => writer.Insert("admitted", Input(), BsonAutoId.Int32));
                if (insert.Wait(Held)) early = Observe(files, table, "direct") ?? "nothing failed";
                hold.Resume.Set();
                insert.Wait(Long).Should().BeTrue();
                insert.Result.Should().Be(1);
            }
            early.Should().BeNull("the outermost call must not return while the close it deferred is still running");
            Observe(files, table, "direct").Should().BeNull();
            using var cold = new LiteDatabase(new ConnectionString { Filename = files.Filename, Connection = ConnectionType.Direct });
            cold.GetCollection("admitted").FindAll().Should().BeEquivalentTo(new[] { Row(1000, 1) });
        }

        // Dispose from inside a retained result's ReadTransform has no live pin to leave: the outermost
        // read closes the connection itself, after the tenure that ended on its own released.
        [OneFileFact]
        public void Dispose_inside_a_read_transform_completes_when_the_outermost_read_returns()
        {
            using var files = new SharedOneFilePublicationFixture();
            SharedEngine writer = null;
            var dispose = 0;
            var pinAtDispose = true;
            Func<string, BsonValue, BsonValue> transform = (_, value) =>
            {
                if (Interlocked.Exchange(ref dispose, 0) == 1)
                {
                    pinAtDispose = writer.Pin != null;
                    writer.Dispose();
                }
                return value;
            };
            var settings = files.Settings;
            settings.ReadTransform = transform;
            var siblingSettings = files.Settings;
            siblingSettings.ReadTransform = transform;
            var sibling = new SharedEngine(siblingSettings);
            writer = new SharedEngine(settings);
            var table = writer.MappedReaderTable;
            string early = null;
            using (var hold = new ReleasingHold())
            {
                EndWriterTenure(writer, sibling, hold);
                sibling.Dispose();
                var read = Task.Run(() =>
                {
                    Volatile.Write(ref dispose, 1);
                    // The read's own fate after its transform disposed the connection is not under test.
                    try { using var result = writer.Query("docs", new Query()); while (result.Read()) { } }
                    catch (ObjectDisposedException) { }
                });
                if (read.Wait(Held)) early = Observe(files, table, "direct") ?? "nothing failed";
                hold.Resume.Set();
                read.Wait(Long).Should().BeTrue();
                dispose.Should().Be(0, "the transform ran and disposed the connection");
                pinAtDispose.Should().BeFalse("the read runs on a snapshot: no live pin is left to a holder");
            }
            early.Should().BeNull("the outermost read must not return while a tenure of its own still releases");
            Observe(files, table, "direct").Should().BeNull();
        }

        // Dispose on the releasing holder thread itself (code running there, here the stage hook) can
        // never wait for that holder: it skips it and returns at once; the close follows the hook.
        [OneFileFact]
        public void Dispose_on_the_releasing_holder_thread_does_not_wait_for_itself()
        {
            using var files = new SharedOneFilePublicationFixture();
            var sibling = new SharedEngine(files.Settings);
            var writer = new SharedEngine(files.Settings);
            var table = writer.MappedReaderTable;
            TimeSpan? onHolder = null;
            using (var hold = new ReleasingHold(() =>
            {
                var elapsed = Stopwatch.StartNew();
                writer.Dispose();
                onHolder = elapsed.Elapsed;
            }))
            {
                hold.Resume.Set();
                EndWriterTenure(writer, sibling, hold);
                SpinWait.SpinUntil(() => onHolder.HasValue, Long).Should().BeTrue();
            }
            onHolder.Value.Should().BeLessThan(SharedEngine.DisposeCallWait / 2, "the holder does not wait for its own release");
            using (var db = new LiteDatabase(sibling, disposeOnClose: false)) Verify(db, 1);
            sibling.Dispose();
            Observe(files, table, "direct").Should().BeNull("the sibling's Dispose was the last and waited for nothing");
        }

        // Dispose from inside another connection's call that holds the main mutex on this thread: the
        // releasing tenure needs nothing that call holds (it released main before the reference), so the
        // wait ends as soon as the holder continues, and both connections finish.
        [OneFileFact]
        public void Dispose_inside_another_connections_writing_call_waits_without_deadlock()
        {
            using var files = new SharedOneFilePublicationFixture();
            var other = new SharedEngine(files.Settings);
            var writer = new SharedEngine(files.Settings);
            var table = writer.MappedReaderTable;
            using var disposing = new ManualResetEventSlim();
            var holderDone = false;
            var disposeSawRelease = false;
            using (var hold = new ReleasingHold(() =>
            {
                // Continue only once the Dispose below has started, so it really waits for this holder.
                disposing.Wait(Long);
                Thread.Sleep(200);
                Volatile.Write(ref holderDone, true);
            }))
            {
                hold.Resume.Set();
                writer.Update("docs", new[] { Row(1, 1) }).Should().Be(1);
                IEnumerable<BsonDocument> Input()
                {
                    // The writer's tenure ended for this call, which owns main now.
                    hold.Reached.Wait(Long).Should().BeTrue();
                    disposing.Set();
                    writer.Dispose();
                    disposeSawRelease = Volatile.Read(ref holderDone);
                    yield return Row(2000, 2);
                }
                var insert = Task.Run(() => other.Insert("other", Input(), BsonAutoId.Int32));
                insert.Wait(Long).Should().BeTrue("neither the Dispose nor the call may deadlock");
                insert.Result.Should().Be(1);
            }
            disposeSawRelease.Should().BeTrue("Dispose returned only after its releasing tenure finished");
            other.Dispose();
            Observe(files, table, "direct").Should().BeNull();
            using var cold = new LiteDatabase(new ConnectionString { Filename = files.Filename, Connection = ConnectionType.Direct });
            cold.GetCollection("other").FindAll().Should().BeEquivalentTo(new[] { Row(2000, 2) });
        }

        // Two threads dispose the same connection: the second returns only after the first has closed
        // it (review D2: it returned at once while the first still waited for the releasing tenure).
        [OneFileFact]
        public void A_second_concurrent_dispose_returns_only_after_the_close()
        {
            using var files = new SharedOneFilePublicationFixture();
            var sibling = new SharedEngine(files.Settings);
            var writer = new SharedEngine(files.Settings);
            var table = writer.MappedReaderTable;
            string early = null;
            using (var hold = new ReleasingHold())
            {
                EndWriterTenure(writer, sibling, hold);
                sibling.Dispose();
                var first = Task.Run(writer.Dispose);
                first.Wait(Held).Should().BeFalse("the first Dispose waits for the releasing tenure");
                var second = Task.Run(writer.Dispose);
                if (second.Wait(Held)) early = Observe(files, table, "direct") ?? "nothing failed";
                hold.Resume.Set();
                first.Wait(Long).Should().BeTrue();
                // Signalled by the first when it has closed, not released by its own bound.
                second.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue("the first Dispose signals the second when it has closed");
            }
            early.Should().BeNull("a second Dispose must not return before the close either");
            Observe(files, table, "direct").Should().BeNull();
        }

        // A long-lived connection notes every tenure that starts to close; released ones are pruned,
        // so the list stays small however many tenures the connection goes through.
        [OneFileFact]
        public void The_list_of_closing_tenures_of_a_long_lived_connection_stays_small()
        {
            using var files = new SharedOneFilePublicationFixture();
            using var sibling = new SharedEngine(files.Settings);
            using var writer = new SharedEngine(files.Settings);
            for (var i = 0; i < 40; i++)
            {
                // Each write takes the writer from the other connection, whose tenure then closes.
                writer.Update("docs", new[] { Row(1, i) }).Should().Be(1);
                sibling.Update("docs", new[] { Row(2, i) }).Should().Be(1);
            }
            writer.EndingPinCount.Should().BeLessOrEqualTo(2, "released tenures are pruned as new ones are noted");
            sibling.EndingPinCount.Should().BeLessOrEqualTo(2);
        }

        // Collects the LiteDB.Shared events of this process.
        private sealed class SharedEvents : System.Diagnostics.Tracing.EventListener
        {
            private readonly System.Collections.Concurrent.ConcurrentQueue<(int Id, object[] Payload)> _events =
                new System.Collections.Concurrent.ConcurrentQueue<(int, object[])>();
            protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
            {
                if (source.Name == "LiteDB.Shared") EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose);
            }
            protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e) =>
                _events.Enqueue((e.EventId, e.Payload?.ToArray() ?? Array.Empty<object>()));
            internal int Overdue(string fileName) =>
                _events.Count(e => e.Id == 3 && Equals(e.Payload.FirstOrDefault(), fileName));
        }

        // A second Dispose on the holder thread the first Dispose waits for (code running there) must
        // not wait for the first: it returns at once, the first completes once the holder resumes.
        [OneFileFact]
        public void A_second_dispose_on_the_awaited_holder_thread_does_not_wait_for_the_first()
        {
            using var files = new SharedOneFilePublicationFixture();
            var sibling = new SharedEngine(files.Settings);
            var writer = new SharedEngine(files.Settings);
            var table = writer.MappedReaderTable;
            using var firstStarted = new ManualResetEventSlim();
            TimeSpan? onHolder = null;
            Task first;
            using (var hold = new ReleasingHold(() =>
            {
                firstStarted.Wait(Long);
                Thread.Sleep(200); // the first Dispose is waiting for this holder now
                var elapsed = Stopwatch.StartNew();
                writer.Dispose();
                onHolder = elapsed.Elapsed;
            }))
            {
                EndWriterTenure(writer, sibling, hold);
                sibling.Dispose();
                first = Task.Run(writer.Dispose);
                firstStarted.Set();
                SpinWait.SpinUntil(() => onHolder.HasValue, Long).Should().BeTrue();
                hold.Resume.Set();
                first.Wait(Long).Should().BeTrue();
            }
            onHolder.Value.Should().BeLessThan(TimeSpan.FromSeconds(2), "the holder never waits for a Dispose that waits for it");
            Observe(files, table, "direct").Should().BeNull();
        }

        // Main held elsewhere (another process's long write); returns a release action.
        private static Action HoldMain(SharedOneFilePublicationFixture files)
        {
            using var held = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                using var main = SharedMutexFactory.Create(SharedMutexNameFactory.Create(files.Filename, files.Settings.SharedMutexNameStrategy));
                try { main.WaitOne(Long); } catch (AbandonedMutexException) { }
                held.Set();
                release.Wait(Long);
                main.ReleaseMutex();
            }) { IsBackground = true };
            holder.Start();
            held.Wait(Long).Should().BeTrue();
            return () => { release.Set(); holder.Join(Long).Should().BeTrue(); release.Dispose(); };
        }

        // An operation of the connection still WAITING for main on another thread holds a tenure and a
        // writer request (participant references). Dispose ends that wait: the operation fails as any
        // call on a disposed connection, and the last Dispose returns with the participant closed.
        // Reviewer's case (r-p3-dispose D1); failed on 5a4786c65 and 4ebe9007d (Dispose ~2 ms, Direct refused).
        [OneFileFact]
        public void Last_dispose_ends_an_operation_waiting_for_main_and_returns_closed()
        {
            using var files = new SharedOneFilePublicationFixture();
            var writer = new SharedEngine(files.Settings);
            var table = writer.MappedReaderTable;
            var releaseMain = HoldMain(files);
            Exception insertError = null;
            Task insert;
            try
            {
                insert = Task.Run(() =>
                {
                    try { writer.Insert("docs", new[] { Row(5000, 1) }, BsonAutoId.Int32); }
                    catch (Exception e) { insertError = e; }
                });
                SpinWait.SpinUntil(() => table.Authority.Requests.Pending, Long).Should().BeTrue("the insert queued for main");
                insert.Wait(200).Should().BeFalse("the insert waits for main");
                var elapsed = Stopwatch.StartNew();
                writer.Dispose();
                elapsed.Elapsed.Should().BeLessThan(SharedEngine.DisposeCallWait);
                // Right after Dispose returned, main still held elsewhere.
                table.Closed.Should().BeTrue("the last Dispose returned, so the participant is closed");
                Observe(files, table, "direct-any").Should().BeNull();
                insert.Wait(TimeSpan.FromSeconds(2)).Should().BeTrue("Dispose ended the wait");
                insertError.Should().BeOfType<ObjectDisposedException>("the waiting call fails as a call after Dispose does");
            }
            finally { releaseMain(); }
        }

        // The cancelled waiter leaves nothing behind: no queued request, no published ticket, the
        // turnstile free; the other connection of the process then writes as usual.
        [OneFileFact]
        public void Dispose_ends_a_waiting_operation_and_leaves_no_request_ticket_or_turnstile()
        {
            using var files = new SharedOneFilePublicationFixture();
            using var other = new SharedEngine(files.Settings);
            var waiter = new SharedEngine(files.Settings);
            var table = waiter.MappedReaderTable;
            var authority = table.Authority;
            using var turn = SharedMutexFactory.Create(SharedMutexNameFactory.Create(files.Filename, files.Settings.SharedMutexNameStrategy) + ".Turn");
            var turnstile = new SharedMutexTurnstile(turn);
            var releaseMain = HoldMain(files);
            try
            {
                Exception insertError = null;
                var insert = Task.Run(() =>
                {
                    try { waiter.Insert("docs", new[] { Row(5001, 1) }, BsonAutoId.Int32); }
                    catch (Exception e) { insertError = e; }
                });
                SpinWait.SpinUntil(turnstile.HasWaiter, Long).Should().BeTrue("the insert waits at the turnstile");
                authority.Map.Load(authority.Block + SharedMemoryLayout.TenureRequest).Should().BeGreaterThan(0, "its ticket is published");
                var elapsed = Stopwatch.StartNew();
                waiter.Dispose();
                insert.Wait(Long).Should().BeTrue();
                elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2), "the wait ends within a poll of Dispose");
                insertError.Should().BeOfType<ObjectDisposedException>();
                authority.Requests.Pending.Should().BeFalse("the cancelled request left the queue");
                authority.Map.Load(authority.Block + SharedMemoryLayout.TenureRequest).Should().Be(0, "no ticket is left to keep a writer yielding");
                turnstile.HasWaiter().Should().BeFalse("the turnstile was given back");
            }
            finally { releaseMain(); }
            other.Update("docs", new[] { Row(1, 7) }).Should().Be(1);
            using var db = new LiteDatabase(other, disposeOnClose: false);
            Verify(db, 7);
        }
    }
}
#endif
