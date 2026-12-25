using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using LiteDB.Tests.Engine;
using Xunit;

namespace LiteDB.Internals
{
    // Abandoned query results (#3135) next to transaction handles. A result created through a
    // handle is an engine cursor owned by that handle: no finalizer, reaper or pool thread
    // releases it, only a call of the handle does, on whatever thread makes that call. The
    // deferred cleanup of an ordinary Shared result can run beside an open handle of the same
    // connection; it must not touch the handle's transaction or its writer ownership.
    [Collection("SharedReaderCleanup")]
    public class TransactionHandleAbandonedResult_Tests
    {
        private const string Direct = "direct", LeaseFile = "lease-file", OneFile = "one-file";

#if NET8_0_OR_GREATER
        [OneFileTheory]
        [InlineData("rollback")]
        [InlineData("dispose")]
        [InlineData("close")]
        public void Mapped_Abandoned_handle_result_stays_with_its_handle_until_another_thread_completes_it(string completion) =>
            Abandoned_handle_result_stays_with_its_handle_until_another_thread_completes_it(OneFile, completion);
#endif

        [Theory]
        [InlineData(Direct, "rollback")]
        [InlineData(Direct, "dispose")]
        [InlineData(Direct, "close")]
        [InlineData(LeaseFile, "rollback")]
        [InlineData(LeaseFile, "dispose")]
        [InlineData(LeaseFile, "close")]
        public void Abandoned_handle_result_stays_with_its_handle_until_another_thread_completes_it(string mode, string completion)
        {
            using var file = new TempFile();
            SharedAbandonedReader_Tests.Seed(file);
            var finalized = 0;
            PageBuffer.FinalizedInUse = _ => Interlocked.Increment(ref finalized);
            try
            {
                var db = Open(file, mode, out _);
                try
                {
                    var tx = db.BeginTransaction();
                    tx.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1000, ["payload"] = "handle" });
                    var weak = AbandonHandleResult(tx);
                    OpenCursors(tx).Should().Be(1);

                    // Collection, finalizers and the Shared reaper all run: none of them owns this result.
                    SharedAbandonedReader_Tests.Collect();
                    SharedReaderCleanup.Drain();
                    SharedAbandonedReader_Tests.Collect();
                    weak.IsAlive.Should().BeFalse("only the caller's guard object is collectable");
                    OpenCursors(tx).Should().Be(1, "a handle's result is released by the handle, never by collection");
                    Volatile.Read(ref finalized).Should().Be(0, "the handle still roots the cursor and its pinned pages");

                    // Any thread may use the handle. Its commit is refused before any change
                    // while the result is open, and the handle stays usable.
                    OnOtherThread(() => Record.Exception(tx.Commit)).Should().BeOfType<InvalidOperationException>();
                    tx.State.Should().Be(LiteTransactionState.Active);
                    OnOtherThread(() => tx.GetCollection("docs").Count()).Should().Be(161);
                    OpenCursors(tx).Should().Be(1);

                    OnOtherThread(() =>
                    {
                        if (completion == "rollback") tx.Rollback();
                        else if (completion == "dispose") tx.Dispose();
                        else db.Dispose();
                        return true;
                    });
                    tx.State.Should().Be(LiteTransactionState.RolledBack);
                    if (completion != "close")
                    {
                        db.TransactionHandles.ActiveCount.Should().Be(0);
                        // Locks and writer ownership are released: ordinary and handle writes proceed.
                        db.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 });
                        using var next = db.BeginTransaction();
                        next.GetCollection("other").Insert(new BsonDocument { ["_id"] = 2 });
                        next.Commit();
                    }
                }
                finally { db.Dispose(); }
                SharedAbandonedReader_Tests.Collect();
                Volatile.Read(ref finalized).Should().Be(0, "completion closed the cursor before its pages could finalize");
            }
            finally { PageBuffer.FinalizedInUse = null; }

            using var reopened = new LiteDatabase(file.Filename);
            Verify(reopened, committed: false);
            reopened.GetCollection("other").Count().Should().Be(completion == "close" ? 0 : 2);
        }

#if NET8_0_OR_GREATER
        [OneFileTheory]
        [InlineData("commit")]
        [InlineData("rollback")]
        [InlineData("dispose")]
        public void Mapped_Deferred_cleanup_of_ordinary_results_runs_beside_an_open_handle_and_inside_its_completion(string completion) =>
            Deferred_cleanup_of_ordinary_results_runs_beside_an_open_handle_and_inside_its_completion(OneFile, completion);
#endif

        // Two ordinary results of the connection are abandoned before the handle begins. The
        // first one's deferred cleanup runs on a pool thread while a statement of the handle
        // executes; the second one's runs while another thread completes the handle, after the
        // engine completion and before the handle returns its writer ownership.
        [Theory]
        [InlineData(LeaseFile, "commit")]
        [InlineData(LeaseFile, "rollback")]
        [InlineData(LeaseFile, "dispose")]
        public void Deferred_cleanup_of_ordinary_results_runs_beside_an_open_handle_and_inside_its_completion(string mode, string completion)
        {
            using var file = new TempFile();
            SharedAbandonedReader_Tests.Seed(file);
            var finalized = 0;
            PageBuffer.FinalizedInUse = _ => Interlocked.Increment(ref finalized);
            var reaper = (Timer)Field(typeof(SharedReaderCleanup), "Reaper").GetValue(null);
            SharedReaderCleanup.Reaping = true; // or the first reader of this process starts it again
            reaper.Change(Timeout.Infinite, Timeout.Infinite);
            var crash = EngineState.SimulateProcessCrash;
            try
            {
                var db = Open(file, mode, out var shared);
                try
                {
                    // The first result is the only one of this thread, which will also run the
                    // handle's statement: on the lease-file path its cleanup asks that thread's
                    // pin to end, and the pin is the handle's by then.
                    var kept = new IBsonDataReader[1];
                    var first = SharedAbandonedReader_Tests.Abandon(shared);
                    OnOtherThread(() => { KeepOrdinaryResult(shared, kept); return true; });
                    Registrations(shared).Should().Be(2);

                    var tx = db.BeginTransaction();
                    var pin = shared.Pin;
                    pin.Should().NotBeNull("a Shared handle reserves the writer on a pin");
                    tx.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1000, ["payload"] = "handle" });

                    SharedAbandonedReader_Tests.Collect();
                    first.IsAlive.Should().BeFalse();
                    Registrations(shared).Should().Be(2, "finalizers only publish the cleanup owner");

                    // 1. While a statement of the handle executes on this thread.
                    var duringStatement = false;
                    IEnumerable<BsonDocument> Input()
                    {
                        yield return new BsonDocument { ["_id"] = 1001, ["payload"] = "handle" };
                        SharedReaderCleanup.Drain();
                        duringStatement = SpinWait.SpinUntil(() => Registrations(shared) == 1, TimeSpan.FromSeconds(10));
                        yield return new BsonDocument { ["_id"] = 1002, ["payload"] = "handle" };
                    }
                    tx.GetCollection("docs").Insert(Input()).Should().Be(2);
                    duringStatement.Should().BeTrue("the cleanup of an ordinary result does not wait for the handle");
                    tx.State.Should().Be(LiteTransactionState.Active);
                    ReferenceEquals(shared.Pin, pin).Should().BeTrue("the cleanup must not end the handle's writer ownership");
                    pin.IsIdle.Should().BeFalse("the handle still holds its pin");
                    tx.GetCollection("docs").Count().Should().Be(163);

                    // 2. Inside the handle's completion on another thread.
                    ReleaseKept(kept);
                    SharedAbandonedReader_Tests.Collect();
                    Registrations(shared).Should().Be(1);
                    var duringCompletion = 0;
                    EngineState.SimulateProcessCrash = stage =>
                    {
                        if (stage != "handle-before-release" || Interlocked.CompareExchange(ref duringCompletion, 1, 0) != 0) return;
                        SharedReaderCleanup.Drain();
                        if (SpinWait.SpinUntil(() => Registrations(shared) == 0, TimeSpan.FromSeconds(10)))
                            Interlocked.Exchange(ref duringCompletion, 2);
                    };
                    OnOtherThread(() =>
                    {
                        if (completion == "commit") tx.Commit();
                        else if (completion == "rollback") tx.Rollback();
                        else tx.Dispose();
                        return true;
                    });
                    EngineState.SimulateProcessCrash = crash;
                    Volatile.Read(ref duringCompletion).Should().Be(2, "the second cleanup ran to its end inside the handle's release");
                    tx.State.Should().Be(completion == "commit" ? LiteTransactionState.Committed : LiteTransactionState.RolledBack);
                    db.TransactionHandles.ActiveCount.Should().Be(0);

                    // The connection and its writer are intact: a successor handle commits.
                    using (var next = db.BeginTransaction())
                    {
                        next.GetCollection("docs").Count().Should().Be(completion == "commit" ? 163 : 160);
                        next.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 });
                        next.Commit();
                    }
                    db.GetCollection("other").Insert(new BsonDocument { ["_id"] = 2 });
                    SharedAbandonedReader_Tests.Collect();
                    Volatile.Read(ref finalized).Should().Be(0, "each cleanup disposed its cursor before its pages could finalize");
                }
                finally { EngineState.SimulateProcessCrash = crash; db.Dispose(); }
            }
            finally
            {
                EngineState.SimulateProcessCrash = crash;
                reaper.Change(20, 20);
                SharedAbandonedReader_Tests.Collect();
                PageBuffer.FinalizedInUse = null;
            }

            for (var pass = 0; pass < 2; pass++)
            {
                using var reopened = new LiteDatabase(file.Filename);
                Verify(reopened, committed: completion == "commit");
                reopened.GetCollection("other").Count().Should().Be(2);
            }
        }

#if NET8_0_OR_GREATER
        [OneFileFact]
        public void Mapped_Handle_begin_waits_behind_an_abandoned_write_query_result_until_its_cleanup() =>
            Handle_begin_waits_behind_an_abandoned_write_query_result_until_its_cleanup(OneFile);
#endif

        // A write query's result keeps the writer ownership. A handle never joins or takes over
        // that ownership: its begin waits like any other writer and starts on its own after
        // the collected result's cleanup has returned it.
        [Theory]
        [InlineData(LeaseFile)]
        public void Handle_begin_waits_behind_an_abandoned_write_query_result_until_its_cleanup(string mode)
        {
            using var file = new TempFile();
            SharedAbandonedReader_Tests.Seed(file);
            var finalized = 0;
            PageBuffer.FinalizedInUse = _ => Interlocked.Increment(ref finalized);
            var reaper = (Timer)Field(typeof(SharedReaderCleanup), "Reaper").GetValue(null);
            SharedReaderCleanup.Reaping = true; // or the first reader of this process starts it again
            reaper.Change(Timeout.Infinite, Timeout.Infinite);
            try
            {
                var db = Open(file, mode, out var shared);
                try
                {
                    var weak = AbandonWriteQuery(shared);
                    var held = shared.Pin;

                    ILiteTransaction tx = null;
                    using var entered = new ManualResetEventSlim();
                    var begin = Task.Factory.StartNew(() =>
                    {
                        entered.Set();
                        tx = db.BeginTransaction();
                        tx.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1000, ["payload"] = "handle" });
                        tx.Commit();
                    }, TaskCreationOptions.LongRunning);
                    entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                    begin.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("a handle does not begin under another owner's writer ownership");

                    SharedAbandonedReader_Tests.Collect();
                    weak.IsAlive.Should().BeFalse();
                    begin.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("finalizers only publish the cleanup owner");
                    db.TransactionHandles.ActiveCount.Should().Be(0);

                    reaper.Change(20, 20);
                    begin.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue("the deferred cleanup returns the ownership and the handle begins");
                    tx.State.Should().Be(LiteTransactionState.Committed);
                    if (held != null) ReferenceEquals(shared.Pin, held).Should().BeFalse("the handle starts its own ownership, not the abandoned result's");
                    db.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 });
                    SharedAbandonedReader_Tests.Collect();
                    Volatile.Read(ref finalized).Should().Be(0);
                }
                finally { reaper.Change(20, 20); db.Dispose(); }
            }
            finally
            {
                reaper.Change(20, 20);
                SharedAbandonedReader_Tests.Collect();
                PageBuffer.FinalizedInUse = null;
            }

            using var reopened = new LiteDatabase(file.Filename);
            reopened.GetCollection("docs").Count().Should().Be(161);
            reopened.GetCollection("docs").FindById(1000)["payload"].AsString.Should().Be("handle");
            reopened.GetCollection("other").Count().Should().Be(1);
        }

        private static LiteDatabase Open(string file, string mode, out SharedEngine shared)
        {
            shared = null;
            if (mode == Direct) return new LiteDatabase(new ConnectionString { Filename = file, Connection = ConnectionType.Direct });
            shared = new SharedEngine(new EngineSettings { Filename = file, SharedOneFile = mode == OneFile });
            return new LiteDatabase(shared);
        }

        private static void Verify(LiteDatabase db, bool committed)
        {
            var docs = db.GetCollection("docs");
            var ids = Enumerable.Range(1, 160).Concat(committed ? Enumerable.Range(1000, 3) : Enumerable.Empty<int>());
            var rows = docs.FindAll().OrderBy(row => row["_id"].AsInt32).ToArray();
            rows.Select(row => row["_id"].AsInt32).Should().Equal(ids);
            rows.Where(row => row["_id"].AsInt32 <= 160).Should().OnlyContain(row => row["payload"].AsString == new string('x', 1024));
            docs.Find(Query.EQ("group", 1)).Select(row => row["_id"].AsInt32).OrderBy(id => id)
                .Should().Equal(Enumerable.Range(1, 160).Where(id => id % 2 == 1));
        }

        private static T OnOtherThread<T>(Func<T> action)
        {
            var result = default(T);
            Exception error = null;
            var thread = new Thread(() =>
            {
                try { result = action(); }
                catch (Exception ex) { error = ex; }
            }) { IsBackground = true };
            thread.Start();
            thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue("the handle call must return");
            error.Should().BeNull();
            return result;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference AbandonHandleResult(ILiteTransaction tx)
        {
            var rows = tx.GetCollection("docs").Query().ToDocuments().GetEnumerator();
            rows.MoveNext().Should().BeTrue();
            return new WeakReference(rows);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void KeepOrdinaryResult(SharedEngine engine, IBsonDataReader[] kept)
        {
            kept[0] = engine.Query("docs", new Query());
            kept[0].Should().BeOfType<SharedDataReader>("the result must exceed the buffering budget");
            kept[0].Read().Should().BeTrue();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReleaseKept(IBsonDataReader[] kept) => kept[0] = null;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference AbandonWriteQuery(SharedEngine engine)
        {
            var reader = engine.Query("docs", new Query { ForUpdate = true });
            reader.Should().BeOfType<SharedDataReader>();
            reader.Read().Should().BeTrue();
            return new WeakReference(reader);
        }

        // The handle transaction's cursors as the engine counts them.
        private static int OpenCursors(ILiteTransaction tx)
        {
            var context = (TransactionContext)Field(typeof(LiteTransaction), "_transaction").GetValue(tx);
            return context?.Transaction?.OpenCursorCount ?? -1;
        }

        // Streaming results of the connection that still hold their registration.
        private static int Registrations(SharedEngine engine)
        {
            var owners = (Dictionary<Thread, int>)Field(typeof(SharedEngine), "_localReaders").GetValue(engine);
            lock (owners) return owners.Values.Sum();
        }

        private static FieldInfo Field(Type type, string name) =>
            type.GetField(name, BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic);
    }
}
