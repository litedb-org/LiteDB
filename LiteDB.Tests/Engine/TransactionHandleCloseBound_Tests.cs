using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Database close waits for a transaction handle call executing on another thread, bounded
    /// like the final close of a Shared connection: a user callback that never returns must not
    /// hang Dispose. Past the bound Dispose returns and raises event 5; the call is not
    /// abandoned: the engine stays open under it, and when it returns its handle is rolled back
    /// and the engine released on a background thread.
    /// </summary>
    public class TransactionHandleCloseBound_Tests
    {
        private static readonly TimeSpan Bound = TransactionHandles.CloseCallWait;

        [Theory]
        [InlineData(false, null)]
        [InlineData(false, "secret")]
        [InlineData(true, null)]
        public void Dispose_returns_at_the_bound_while_a_handle_callback_never_returns(bool shared, string password)
        {
            using var file = new TempFile();
            var settings = new ConnectionString
            {
                Filename = file, Password = password,
                Connection = shared ? ConnectionType.Shared : ConnectionType.Direct
            };
            using (var seed = new LiteDatabase(settings)) seed.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 0 });

            using var events = new HandleCallOverdueEvents(file.Filename);
            var entered = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            IEnumerable<BsonDocument> Blocking()
            {
                yield return new BsonDocument { ["_id"] = 1 };
                entered.Set();
                // Stands for a callback that never returns: released only after the assertions.
                release.Wait();
                yield return new BsonDocument { ["_id"] = 2 };
            }

            var db = new LiteDatabase(settings);
            var tx = db.BeginTransaction();
            Exception callError = null;
            var call = Task.Run(() =>
            {
                try { tx.GetCollection("rows").InsertBulk(Blocking()); }
                catch (Exception error) { callError = error; }
            });
            Task<TimeSpan> close = null;
            try
            {
                entered.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the handle call reached its callback");
                close = Task.Run(() =>
                {
                    var clock = Stopwatch.StartNew();
                    db.Dispose();
                    return clock.Elapsed;
                });

                close.Wait(Bound + TimeSpan.FromSeconds(20)).Should().BeTrue("Dispose is bounded while the callback never returns");
                close.Result.Should().BeGreaterThanOrEqualTo(Bound - TimeSpan.FromMilliseconds(50), "Dispose waits its bound first");
                events.Count.Should().Be(1, "the overdue close is reported once, by event 5");
                call.IsCompleted.Should().BeFalse("the call was not abandoned");
                tx.State.Should().Be(LiteTransactionState.Active, "the handle is rolled back only after its call returns");
                ((Action)(() => db.GetCollection("rows").Count())).Should().Throw<LiteException>("the database is closed");
                var begin = Record.Exception(() => db.BeginTransaction());
                if (shared) begin.Should().BeOfType<ObjectDisposedException>();
                else begin.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);

                // A second Dispose waits for the background close within the same bound, and returns.
                var second = Stopwatch.StartNew();
                db.Dispose();
                second.Elapsed.Should().BeGreaterThanOrEqualTo(Bound - TimeSpan.FromMilliseconds(50));
                events.Count.Should().Be(2);
            }
            finally
            {
                release.Set();
                call.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the call returns once its callback does");
                close?.Wait(TimeSpan.FromSeconds(30));
            }

            callError.Should().BeNull("the call ran to its end on the open engine");
            Within(TimeSpan.FromSeconds(30), () => tx.State == LiteTransactionState.RolledBack)
                .Should().BeTrue("the background close rolled the handle back after its call returned");
            // The background close then released the engine: a third Dispose returns at once.
            var third = Stopwatch.StartNew();
            db.Dispose();
            third.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
            events.Count.Should().Be(2);

            // Released for real: an exclusive (Direct) open succeeds, and nothing uncommitted survived.
            for (var reopen = 0; reopen < 2; reopen++)
            {
                using var cold = OpenWithin(new ConnectionString { Filename = file, Password = password }, TimeSpan.FromSeconds(30));
                cold.GetCollection("rows").FindAll().Select(row => row["_id"].AsInt32).Should().Equal(0);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_close_past_the_bound_whose_rollback_fails_still_releases_the_engine(bool engineDisposeThrows)
        {
            // The close passes its bound, then settling the handle fails (its rollback write fails).
            // Nobody observes that failure, so the background close must still release the engine,
            // and attach an engine dispose error to the failure.
            using var file = new TempFile();
            var settings = new ConnectionString { Filename = file };
            using (var seed = new LiteDatabase(settings)) seed.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 0 });

            using var events = new HandleCallOverdueEvents(file.Filename);
            var entered = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            IEnumerable<BsonDocument> Blocking()
            {
                // New pages: the rollback has to write them back.
                yield return new BsonDocument { ["_id"] = 1, ["pad"] = new string('x', 20000) };
                entered.Set();
                release.Wait();
                yield return new BsonDocument { ["_id"] = 2 };
            }

            var disposeError = new IOException("injected engine dispose fault");
            var db = engineDisposeThrows
                ? new LiteDatabase(new DisposeFaultEngine(new EngineSettings { Filename = file.Filename }, disposeError))
                : new LiteDatabase(settings);
            var engine = (LiteEngine)typeof(LiteDatabase).GetField("_engine", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(db);
            var state = (EngineState)typeof(LiteEngine).GetField("_state", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(engine);
            var tx = db.BeginTransaction();
            var rollbackFault = new InvalidOperationException("injected rollback write fault");
            Exception callError = null;
            var call = Task.Run(() =>
            {
                try { tx.GetCollection("rows").InsertBulk(Blocking()); }
                catch (Exception error) { callError = error; }
            });
            try
            {
                entered.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the handle call reached its callback");
                var close = Task.Run(() =>
                {
                    var clock = Stopwatch.StartNew();
                    db.Dispose();
                    return clock.Elapsed;
                });
                close.Wait(Bound + TimeSpan.FromSeconds(20)).Should().BeTrue("Dispose is bounded while the callback blocks");
                close.Result.Should().BeGreaterThanOrEqualTo(Bound - TimeSpan.FromMilliseconds(50), "the close passed its bound");
                // Event 5 names the connection string's file; a database built on an engine has none.
                if (!engineDisposeThrows) events.Count.Should().Be(1, "the overdue close is reported once, by event 5");
                state.Disposed.Should().BeFalse("the engine stays open under the executing call");
                // Armed only now: the rollback the background close runs after the call returns is the next write.
                ((LiteTransaction)tx).Storage.SimulateDiskWriteFail = _ => throw rollbackFault;
            }
            finally
            {
                release.Set();
                call.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the call returns once its callback does");
            }

            callError.Should().BeNull("the call ran to its end on the open engine");
            // The failed rollback write also stops the engine; the exclusive reopen below proves the release.
            Within(TimeSpan.FromSeconds(30), () => state.Disposed)
                .Should().BeTrue("the engine is closed after its call returned and the rollback failed");
            tx.State.Should().NotBe(LiteTransactionState.Active);
            tx.State.Should().NotBe(LiteTransactionState.Committed);
            if (engineDisposeThrows)
                Within(TimeSpan.FromSeconds(30), () => rollbackFault.Data.Contains("LiteDB.EngineDisposeError"))
                    .Should().BeTrue("the engine dispose error is attached to the close failure");
            if (engineDisposeThrows) rollbackFault.Data["LiteDB.EngineDisposeError"].Should().BeSameAs(disposeError);
            else rollbackFault.Data.Contains("LiteDB.EngineDisposeError").Should().BeFalse();

            // A later Dispose returns at once, and an exclusive (Direct) open succeeds with nothing uncommitted.
            var later = Stopwatch.StartNew();
            db.Dispose();
            later.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
            for (var reopen = 0; reopen < 2; reopen++)
            {
                using var cold = OpenWithin(new ConnectionString { Filename = file }, TimeSpan.FromSeconds(30));
                cold.GetCollection("rows").FindAll().Select(row => row["_id"].AsInt32).Should().Equal(0);
            }
        }

        [Fact]
        public void Dispose_waits_for_a_call_that_returns_within_the_bound()
        {
            // Positive control: below the bound the close is unchanged and synchronous.
            using var file = new TempFile();
            using var events = new HandleCallOverdueEvents(file.Filename);
            var entered = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            IEnumerable<BsonDocument> Slow()
            {
                yield return new BsonDocument { ["_id"] = 1 };
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }

            var db = new LiteDatabase(new ConnectionString { Filename = file });
            var tx = db.BeginTransaction();
            var call = Task.Run(() => tx.GetCollection("rows").InsertBulk(Slow()));
            entered.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            var close = Task.Run(() => db.Dispose());
            close.Wait(500).Should().BeFalse("Dispose waits for the executing call");
            release.Set();
            close.Wait(Bound).Should().BeTrue();
            close.GetAwaiter().GetResult();
            call.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            tx.State.Should().Be(LiteTransactionState.RolledBack, "the handle was rolled back before Dispose returned");
            events.Count.Should().Be(0);
            using var cold = new LiteDatabase(new ConnectionString { Filename = file });
            cold.GetCollection("rows").Count().Should().Be(0);
        }

        private static bool Within(TimeSpan limit, Func<bool> condition)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                if (clock.Elapsed > limit) return false;
                Thread.Sleep(10);
            }
            return true;
        }

        private static LiteDatabase OpenWithin(ConnectionString settings, TimeSpan limit)
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                try { return new LiteDatabase(settings); }
                catch (Exception error) when ((error is IOException || error is LiteException) && clock.Elapsed < limit) { Thread.Sleep(20); }
            }
        }

        // An engine whose dispose releases everything and then throws.
        private sealed class DisposeFaultEngine : LiteEngine
        {
            private readonly Exception _error;
            internal DisposeFaultEngine(EngineSettings settings, Exception error) : base(settings) { _error = error; }
            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (disposing) throw _error;
            }
        }

        // Counts DisposeHandleCallOverdue (id 5) events of the LiteDB.Shared source for one file.
        private sealed class HandleCallOverdueEvents : EventListener
        {
            private readonly string _filename;
            private int _count;
            internal HandleCallOverdueEvents(string filename) { _filename = filename; }
            internal int Count => Volatile.Read(ref _count);
            protected override void OnEventSourceCreated(EventSource source)
            {
                if (source.Name == "LiteDB.Shared") EnableEvents(source, EventLevel.Verbose);
            }
            protected override void OnEventWritten(EventWrittenEventArgs e)
            {
                if (e.EventId == 5 && e.Payload?.FirstOrDefault() as string == _filename) Interlocked.Increment(ref _count);
            }
        }
    }
}
