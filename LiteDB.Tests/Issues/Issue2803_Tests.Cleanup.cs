using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>The other places that roll back after a failure, and what an exception can carry.</summary>
    public partial class Issue2803_Tests
    {
        /// <summary>A transaction whose pages could not be written only rolls back; Commit says why, also when that fails.</summary>
        [Theory]
        [InlineData("explicit", true)]
        [InlineData("explicit", false)]
        [InlineData("handle", true)]
        [InlineData("handle", false)]
        public void Commit_after_a_failed_safepoint_names_that_failure_when_the_rollback_fails(string owner, bool io)
        {
            using var file = new Database(null);
            file.Seed();
            var first = new UnauthorizedAccessException("injected EACCES on a safepoint");
            var second = new Fault(io ? new IOException("injected rollback failure") : new InvalidOperationException("injected rollback failure"));
            using (var engine = new LiteEngine(SmallTransactions(file)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                Exception failure;
                if (owner == "explicit")
                {
                    FailSafepoint(db, engine, first);
                    engine.SimulateDiskWriteFail = second.Hit;
                    failure = Record.Exception(() => db.Commit());
                }
                else
                {
                    using var transaction = db.BeginTransaction();
                    FailSafepoint(transaction, engine, first);
                    engine.SimulateDiskWriteFail = second.Hit;
                    failure = Record.Exception(() => transaction.Commit());
                    transaction.State.Should().Be(LiteTransactionState.Failed);
                }

                second.Hits.Should().Be(1);
                failure.Should().BeOfType<LiteException>().Which.Message.Should().Contain("can only be rolled back");
                failure.InnerException.Should().BeSameAs(first);
                Attached(failure, second.Error);
                Record.Exception(() => db.GetCollection("rows").Count()).InnerException.Should().BeSameAs(second.Error);
            }
            file.Verify();
        }

        /// <summary>The same when the rollback works: the handle has failed, it was not rolled back on request.</summary>
        [Fact]
        public void Handle_whose_safepoint_failed_is_failed_after_commit()
        {
            using var file = new Database(null);
            file.Seed();
            var first = new UnauthorizedAccessException("injected EACCES on a safepoint");
            using (var engine = new LiteEngine(SmallTransactions(file)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            using (var transaction = db.BeginTransaction())
            {
                FailSafepoint(transaction, engine, first);
                engine.SimulateDiskWriteFail = null;

                var failure = Record.Exception(() => transaction.Commit());

                failure.Should().BeOfType<LiteException>().Which.InnerException.Should().BeSameAs(first);
                failure.Data.Contains(RollbackKey).Should().BeFalse();
                transaction.State.Should().Be(LiteTransactionState.Failed);
                db.GetCollection("rows").Insert(Row(20));
            }
            file.Verify(20);
        }

        /// <summary>
        /// BeginTrans and Commit refuse while a cursor is open. When the database was disposed during the call, its end rolls
        /// the transaction back, and a failure there must not hide the refusal.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Refused_begin_or_commit_of_a_disposed_database_reports_the_refusal(bool commit)
        {
            using var file = new Database(null);
            file.Seed();
            using (var survivor = new LiteEngine(file.Settings()))
            {
                var engine = new LiteEngine(file.Settings());
                var fault = new Fault(new IOException("injected rollback failure"));
                Exception failure = null;
                using var ready = new ManualResetEventSlim();
                using var go = new ManualResetEventSlim();
                var caller = new Thread(() =>
                {
                    engine.BeginTrans();
                    engine.Insert("rows", new[] { Row(9, 20000) }, BsonAutoId.Int32);
                    ((TransactionMonitor)Field(engine, "_monitor")).Transactions.Single().AddCursor(new CursorInfo("rows", new Query()));
                    ready.Set();
                    go.Wait(Bound);
                    failure = Record.Exception(() => commit ? engine.Commit() : engine.BeginTrans());
                }) { IsBackground = true };
                caller.Start();
                ready.Wait(Bound).Should().BeTrue();
                var transaction = ((TransactionMonitor)Field(engine, "_monitor")).Transactions.Single();
                lock (Field(transaction, "_openCursors"))
                {
                    go.Set();
                    // Inside the call: it waits for the list of cursors.
                    SpinWait.SpinUntil(() => (int)Field(transaction, "_calls") == 1 && caller.ThreadState.HasFlag(ThreadState.WaitSleepJoin), Bound).Should().BeTrue();
                    engine.Dispose();
                    engine.SimulateDiskWriteFail = fault.Hit;
                }
                caller.Join(Bound).Should().BeTrue();

                fault.Hits.Should().Be(1);
                failure.Should().BeOfType<LiteException>().Which.Message.Should().Contain("open cursors");
                Attached(failure, fault.Error);
                Record.Exception(() => survivor.Query("rows", new Query())).InnerException.Should().BeSameAs(fault.Error);
            }
            file.Verify();
        }

        [Fact]
        public void Dispose_during_the_failing_rollback_of_a_commit_reports_a_closed_database_and_the_first_error()
        {
            using var file = new Database(null);
            file.Seed();
            var first = new UnauthorizedAccessException("injected EACCES on a safepoint");
            using (var engine = new LiteEngine(SmallTransactions(file)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                FailSafepoint(db, engine, first);
                Task closing = null;
                using var begun = new ManualResetEventSlim();
                ((EngineState)Field(engine, "_state")).CloseBegun = begun.Set;
                var fault = new Fault(new IOException("injected rollback failure"))
                {
                    Before = () =>
                    {
                        closing = Task.Factory.StartNew(engine.Dispose, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        begun.Wait(Bound).Should().BeTrue();
                    }
                };
                engine.SimulateDiskWriteFail = fault.Hit;

                var failure = Record.Exception(() => db.Commit());
                closing.Wait(Bound).Should().BeTrue();

                fault.Hits.Should().Be(1);
                failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
                failure.InnerException.InnerException.Should().BeSameAs(first);
                failure.InnerException.Data[RollbackKey].ToString().Should().Contain("injected rollback failure");
            }
            file.Verify();
        }

        /// <summary>A write that waits for the collection of the failing transaction ends with it and saves nothing.</summary>
        [Theory]
        [InlineData("auto")]
        [InlineData("explicit")]
        [InlineData("handle")]
        public void Waiting_writer_ends_when_the_rollback_fails(string owner)
        {
            using var file = new Database(null);
            file.Seed();
            using (var engine = new LiteEngine(file.Settings()))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                Exception waited = null;
                var waiting = false;
                var waiter = new Thread(() => waited = Record.Exception(() => db.GetCollection("rows").Insert(Row(20)))) { IsBackground = true };
                var fault = new Fault(new IOException("injected rollback failure"))
                {
                    // The failing transaction still holds the collection here.
                    Before = () =>
                    {
                        waiter.Start();
                        waiting = SpinWait.SpinUntil(() => (waiter.ThreadState & ThreadState.WaitSleepJoin) != 0 && engine.GetMonitor().Transactions.Count == 2, Bound);
                    }
                };

                var failure = Fail(db, engine, owner, "insert", fault, null);

                waiting.Should().BeTrue("the other write waits in a transaction of its own");
                failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
                Attached(failure, fault.Error);
                waiter.Join(Bound).Should().BeTrue("nobody releases the lock later");
                waited.Should().NotBeNull("a stopped engine saves nothing");
                fault.Hits.Should().Be(1);
            }
            file.Verify();
        }

        /// <summary>Code of the caller that fails inside a handle call: the handle rolls back, not the engine.</summary>
        [Theory]
        [InlineData("plain")]
        [InlineData("read-only")]
        [InlineData("null")]
        [InlineData("throws")]
        [InlineData("text-only")]
        public void Handle_reports_the_first_error_when_its_own_rollback_fails(string data)
        {
            using var file = new Database(null);
            file.Seed();
            using (var engine = new LiteEngine(file.Settings()))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            using (var transaction = db.BeginTransaction())
            {
                transaction.GetCollection("rows").Insert(Row(9, 20000));
                var fault = new Fault(new IOException("injected rollback failure"));
                engine.SimulateDiskWriteFail = fault.Hit;
                var first = data == "plain" ? new FormatException("the caller's code failed") : (Exception)new StubbornException(data);

                var failure = Record.Exception(() => ((LiteTransaction)transaction).Run<int>(() => throw first));

                fault.Hits.Should().Be(1);
                failure.Should().BeSameAs(first);
                if (data == "plain") Attached(failure, fault.Error, "LiteDB.TransactionCleanupError");
                if (data == "text-only") failure.Data["LiteDB.TransactionCleanupError"].Should().BeOfType<string>().Which.Should().Contain(fault.Error.Message);
                transaction.State.Should().Be(LiteTransactionState.Failed);
                Record.Exception(() => db.GetCollection("rows").Count()).InnerException.Should().BeSameAs(fault.Error);
            }
            file.Verify();
        }

        /// <summary>FileStorage rolls its own transaction back after a failed write: it sees an engine that this write's rollback stopped.</summary>
        [Theory]
        [InlineData("io")]
        [InlineData("other")]
        [InlineData("damage")]
        public void Upload_reports_the_failed_write_itself(string kind)
        {
            using var file = new Database(null);
            file.Seed();
            using (var engine = new LiteEngine(file.Settings()))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.FileStorage.Upload("a", "a.bin", new MemoryStream(new byte[10]));
                db.GetCollection("_chunks").EnsureIndex("n", "$._id.n", unique: true);
                // The engine throws a damage failure again as it is, any other one inside a new exception.
                var fault = new Fault(kind == "io" ? new IOException("injected rollback failure") :
                    kind == "other" ? new InvalidOperationException("injected rollback failure") :
                    (Exception)LiteException.InvalidDatafileState("injected rollback failure"));
                engine.SimulateDiskWriteFail = fault.Hit;

                var failure = Record.Exception(() => db.FileStorage.Upload("b", "b.bin", new MemoryStream(new byte[600000])));

                fault.Hits.Should().Be(1);
                failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
                failure.Data[RollbackKey].ToString().Should().Contain("injected rollback failure");
            }
            // Damage marks the file; its next open refuses or repairs it, which other tests cover.
            if (kind != "damage") file.Verify();
        }

        [Fact]
        public void Interrupt_that_ends_the_rollback_stays_with_the_thread()
        {
            using var file = new Database(null);
            file.Seed();
            using (var engine = new LiteEngine(file.Settings()))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                Exception failure = null, next = null;
                OnAnotherThread(() =>
                {
                    failure = Fail(db, engine, "auto", "insert", new Fault(new ThreadInterruptedException()), null);
                    next = Record.Exception(() => Thread.Sleep(1));
                });
                failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
                next.Should().BeOfType<ThreadInterruptedException>();
            }
            file.Verify();
        }

        [Fact]
        public void Attaching_never_throws_and_falls_back_to_text()
        {
            var cleanup = new IOException("cleanup");
            var texts = new StubbornException("text-only");
            texts.Attach("key", cleanup);
            texts.Data["key"].Should().Be(cleanup.ToString());
            texts.Carries("key", cleanup).Should().BeTrue();
            Record.Exception((Action)(() => throw cleanup));
            texts.Carries("key", cleanup).Should().BeTrue("throwing it again changes only its stack trace");
            texts.Carries("key", new IOException("another")).Should().BeFalse();
            texts.Attach("mute", new Mute());
            texts.Data.Contains("mute").Should().BeFalse();

            var plain = new FormatException("first");
            plain.Attach("key", plain);
            plain.Data.Count.Should().Be(0, "an exception does not carry itself");
            plain.Attach("key", cleanup);
            plain.Carries("key", cleanup).Should().BeTrue();
            plain.Carries("other", cleanup).Should().BeFalse();

            var second = new IOException("second cleanup");
            plain.Attach("key", second);
            plain.Data["key"].Should().BeSameAs(cleanup, "the first failed cleanup stays");
            cleanup.Data["key"].Should().BeSameAs(second);
            plain.Carries("key", second).Should().BeTrue();
            plain.Attach("key", new IOException("third cleanup"));
            second.Data.Count.Should().Be(0, "it does not grow with every call on a stopped engine");
            var list = new AggregateException(cleanup, second);
            plain.Replace("key", list);
            plain.Data["key"].Should().BeSameAs(list);
            list.Data.Count.Should().Be(0);
        }

        private static EngineSettings SmallTransactions(Database file)
        {
            var settings = file.Settings();
            settings.TransactionPageLimit = 6;
            return settings;
        }

        /// <summary>An explicit transaction whose query reached a safepoint that could not write.</summary>
        private static void FailSafepoint(LiteDatabase db, LiteEngine engine, Exception error)
        {
            db.BeginTrans().Should().BeTrue();
            db.GetCollection("rows").Insert(Row(10, 20000));
            engine.SimulateDiskWriteFail = _ => throw error;
            Record.Exception(() => db.GetCollection("rows").FindAll().ToList()).Should().BeSameAs(error);
        }

        /// <summary>A failed statement ends a handle; only the engine's own call leaves it open.</summary>
        private static void FailSafepoint(ILiteTransaction transaction, LiteEngine engine, Exception error)
        {
            transaction.GetCollection("rows").Insert(Row(10, 20000));
            using (TransactionContext.Enter(Context(transaction)))
            {
                engine.SimulateDiskWriteFail = _ => throw error;
                var pages = Context(transaction).Transaction;
                pages.MaxTransactionSize = 1;
                Record.Exception(() => pages.Safepoint()).Should().BeSameAs(error);
            }
        }

        private static TransactionContext Context(ILiteTransaction transaction) => (TransactionContext)Field(transaction, "_transaction");
    }
}
