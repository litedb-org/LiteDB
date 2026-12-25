using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// A failed statement rolls its transaction back. When that rollback failed too, the caller got only the
    /// rollback's error, and the reason of the failed statement was gone (#2803). Now the first error is
    /// thrown and carries the rollback's error; the engine still stops and its next call throws that one.
    /// </summary>
    [Trait("Category", "IoSafety")]
    [Collection("DirectProcessHost")]
    public partial class Issue2803_Tests
    {
        private const string RollbackKey = "LiteDB.StatementRollback";
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        public static IEnumerable<object[]> Failures()
        {
            foreach (var shared in new[] { false, true })
            foreach (var password in new[] { null, "secret" })
            foreach (var owner in new[] { "auto", "explicit", "handle" })
            foreach (var statement in new[] { "insert", "update", "upsert", "ensure-index", "input" })
            foreach (var io in new[] { true, false })
                yield return new object[] { shared, password, owner, statement, io };
        }

        [Theory]
        [MemberData(nameof(Failures))]
        public void Failed_rollback_does_not_hide_why_the_statement_failed(bool shared, string password, string owner, string statement, bool io)
        {
            using var file = new Database(password);
            file.Seed();
            var fault = new Fault(io ? new IOException("injected rollback failure") : new InvalidOperationException("injected rollback failure"));
            var input = new FormatException("the caller's documents end here");
            ILiteEngine engine = shared ? new SharedEngine(file.Settings()) : new LiteEngine(file.Settings());
            using (engine)
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var failure = Fail(db, engine, owner, statement, fault, input);

                fault.Hits.Should().Be(1, "the rollback reached the write that fails, and nothing was retried on the failed handle");
                if (statement == "input") failure.Should().BeSameAs(input);
                else failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
                Attached(failure, fault.Error);

                if (shared)
                {
                    // A Shared call starts from the log again: the connection recovers by itself.
                    if (owner == "explicit")
                    {
                        Record.Exception(() => db.Commit()).Should().NotBeNull("the engine that held the transaction stopped")
                            .And.Subject.As<Exception>().InnerException.Should().BeSameAs(fault.Error);
                    }
                    db.Commit().Should().BeFalse("no transaction is left");
                    Exception peerFailure = null;
                    OnAnotherThread(() => peerFailure = Record.Exception(() => InsertWithPeer(file)));
                    peerFailure.Should().BeNull("the failed statement holds no lock");
                    db.GetCollection("rows").Insert(Row(21));
                }
                else
                {
                    var data = TempFile.ReadAllBytesShared(file.Filename);
                    var log = file.LogBytes();
                    Exception other = null;
                    OnAnotherThread(() => other = Record.Exception(() => db.GetCollection("rows").Insert(Row(20))));
                    foreach (var next in new[] { other, Record.Exception(() => db.GetCollection("rows").Count()) })
                    {
                        next.Should().NotBeNull("the engine stopped");
                        next.Message.Should().StartWith("Engine closed after").And.Contain(fault.Error.Message);
                        next.InnerException.Should().BeSameAs(fault.Error, "the storage failure stays visible");
                    }
                    engine.Dispose();
                    fault.Hits.Should().Be(1, "no write goes through the handles of a stopped engine");
                    TempFile.ReadAllBytesShared(file.Filename).Should().Equal(data);
                    file.LogBytes().Should().Equal(log);
                }
            }
            file.Verify(shared ? new[] { 20, 21 } : new int[0]);
        }

        [Theory]
        [InlineData(false, "auto")]
        [InlineData(false, "explicit")]
        [InlineData(false, "handle")]
        [InlineData(true, "auto")]
        [InlineData(true, "explicit")]
        [InlineData(true, "handle")]
        public void Successful_rollback_reports_only_the_failure_and_the_engine_goes_on(bool shared, string owner)
        {
            foreach (var statement in new[] { "insert", "update", "upsert", "ensure-index", "input" })
            {
                using var file = new Database(null);
                file.Seed();
                var input = new FormatException("the caller's documents end here");
                ILiteEngine engine = shared ? new SharedEngine(file.Settings()) : new LiteEngine(file.Settings());
                using (engine)
                using (var db = new LiteDatabase(engine, disposeOnClose: false))
                {
                    var failure = Fail(db, engine, owner, statement, null, input);

                    if (statement == "input") failure.Should().BeSameAs(input);
                    else failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
                    failure.Data.Contains(RollbackKey).Should().BeFalse("the rollback worked");
                    db.Commit().Should().BeFalse("the failed statement ended its transaction");
                    db.GetCollection("rows").Insert(Row(20));
                    OnAnotherThread(() => db.GetCollection("rows").Insert(Row(21)));
                }
                file.Verify(20, 21);
            }
        }

        /// <summary>Exceptions of the caller's code decide what their Data accepts; none may bring the masking back.</summary>
        [Theory]
        [InlineData("read-only")]
        [InlineData("null")]
        [InlineData("throws")]
        public void First_error_survives_when_it_cannot_carry_the_second(string data)
        {
            using var file = new Database(null);
            file.Seed();
            var fault = new Fault(new IOException("injected rollback failure"));
            var input = new StubbornException(data);
            using (var engine = new LiteEngine(file.Settings()))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                Fail(db, engine, "auto", "input", fault, input).Should().BeSameAs(input);
                fault.Hits.Should().Be(1);
                Record.Exception(() => db.GetCollection("rows").Count()).Should().BeOfType<IOException>()
                    .Which.InnerException.Should().BeSameAs(fault.Error, "the next call still reports the storage failure");
            }
            file.Verify();
        }

        /// <summary>The first error keeps its stack trace: it is rethrown, not thrown anew.</summary>
        [Fact]
        public void First_error_still_shows_where_it_happened()
        {
            using var file = new Database(null);
            file.Seed();
            using var engine = new LiteEngine(file.Settings());
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var failure = Fail(db, engine, "auto", "input", new Fault(new IOException("injected rollback failure")), new FormatException("input"));
            failure.StackTrace.Should().Contain(nameof(Documents));
        }

        [Theory]
        [InlineData("auto")]
        [InlineData("explicit")]
        public void Dispose_during_the_failing_rollback_reports_a_closed_database_and_the_first_error(string owner)
        {
            using var file = new Database(null);
            file.Seed();
            using (var engine = new LiteEngine(file.Settings()))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var state = (EngineState)Field(engine, "_state");
                Task closing = null;
                using var begun = new ManualResetEventSlim();
                state.CloseBegun = begun.Set;
                var fault = new Fault(new IOException("injected rollback failure"))
                {
                    Before = () =>
                    {
                        closing = Task.Factory.StartNew(engine.Dispose, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        begun.Wait(Bound).Should().BeTrue();
                    }
                };

                var failure = Fail(db, engine, owner, "insert", fault, null);
                closing.Wait(Bound).Should().BeTrue();

                fault.Hits.Should().Be(1);
                var closed = failure.Should().BeOfType<LiteException>().Which;
                closed.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
                closed.InnerException.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
                closed.InnerException.Data.Contains(RollbackKey).Should().BeTrue();
            }
            file.Verify();
        }

        /// <summary>A transaction whose pages could not be written only rolls back; Commit says why, also when that fails.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Commit_after_a_failed_safepoint_names_that_failure_when_the_rollback_fails(bool io)
        {
            using var file = new Database(null);
            file.Seed();
            var first = new UnauthorizedAccessException("injected EACCES on a safepoint");
            var second = io ? new IOException("injected rollback failure") : (Exception)new InvalidOperationException("injected rollback failure");
            var settings = file.Settings();
            settings.TransactionPageLimit = 6;
            using (var engine = new LiteEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.BeginTrans().Should().BeTrue();
                db.GetCollection("rows").Insert(Row(10, 20000));
                engine.SimulateDiskWriteFail = _ => throw first;
                Record.Exception(() => db.GetCollection("rows").FindAll().ToList()).Should().BeSameAs(first);
                engine.SimulateDiskWriteFail = _ => throw second;

                var failure = Record.Exception(() => db.Commit());

                failure.Should().BeOfType<LiteException>().Which.Message.Should().Contain("can only be rolled back");
                failure.InnerException.Should().BeSameAs(first);
                Attached(failure, second);
                Record.Exception(() => db.GetCollection("rows").Count()).InnerException.Should().BeSameAs(second);
            }
            file.Verify();
        }

        /// <summary>
        /// A call that a wait refusal ends leaves its transaction alone. When its database was disposed meanwhile,
        /// the end of the call rolls that transaction back, and a failure there must not hide the refusal.
        /// </summary>
        [Fact]
        public void Refused_write_of_a_disposed_database_reports_the_refusal()
        {
            using var file = new Database(null);
            file.Seed();
            using (var survivor = new LiteEngine(file.Settings()))
            {
                var engine = new LiteEngine(file.Settings());
                var fault = new Fault(new IOException("injected rollback failure"));
                engine.BeginTrans();
                engine.Insert("rows", new[] { Row(9, 20000) }, BsonAutoId.Int32);
                var monitor = (TransactionMonitor)Field(engine, "_monitor");
                var refusal = new TransactionWaitRefusedException(monitor.Transactions.Single().Lease.LockOwner);
                IEnumerable<BsonDocument> Refused()
                {
                    OnAnotherThread(engine.Dispose);
                    engine.SimulateDiskWriteFail = fault.Hit;
                    throw refusal;
#pragma warning disable CS0162
                    yield break;
#pragma warning restore CS0162
                }

                var failure = Record.Exception(() => engine.Insert("rows", Refused(), BsonAutoId.Int32));

                fault.Hits.Should().Be(1);
                failure.Should().BeSameAs(refusal);
                Attached(failure, fault.Error);
                Record.Exception(() => survivor.Query("rows", new Query())).InnerException.Should().BeSameAs(fault.Error);
            }
            file.Verify();
        }

        /// <summary>The same when a query fails in a transaction whose database was disposed meanwhile.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Failed_query_of_a_disposed_database_reports_its_own_error(bool firstDocument)
        {
            using var file = new Database(null);
            file.Seed();
            using (var survivor = new LiteEngine(file.Settings()))
            {
                var fault = new Fault(new IOException("injected rollback failure"));
                var input = new FormatException("the caller's transform failed");
                LiteEngine engine = null;
                var settings = file.Settings();
                var armed = false;
                var reads = 0;
                engine = new LiteEngine(settings);
                engine.BeginTrans();
                engine.Insert("rows", new[] { Row(9, 20000) }, BsonAutoId.Int32);
                IEnumerable<BsonDocument> Source()
                {
                    while (true)
                    {
                        if (++reads == (firstDocument ? 1 : 2) && armed)
                        {
                            OnAnotherThread(engine.Dispose);
                            engine.SimulateDiskWriteFail = fault.Hit;
                            throw input;
                        }
                        yield return new BsonDocument { ["n"] = reads };
                    }
                }
                engine.RegisterSystemCollection("$failing", () => Source());
                armed = true;

                var failure = Record.Exception(() =>
                {
                    using var reader = engine.Query("$failing", new Query());
                    while (reader.Read()) { }
                });

                fault.Hits.Should().Be(1);
                failure.Should().BeSameAs(input);
                Attached(failure, fault.Error);
                Record.Exception(() => survivor.Query("rows", new Query())).InnerException.Should().BeSameAs(fault.Error);
            }
            file.Verify();
        }

        /// <summary>FileStorage rolls its own transaction back after a failed write: it sees an engine that this write's rollback stopped.</summary>
        [Fact]
        public void Upload_reports_the_failed_write_itself()
        {
            using var file = new Database(null);
            file.Seed();
            using (var engine = new LiteEngine(file.Settings()))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.FileStorage.Upload("a", "a.bin", new MemoryStream(new byte[10]));
                db.GetCollection("_chunks").EnsureIndex("n", "$._id.n", unique: true);
                var fault = new Fault(new IOException("injected rollback failure"));
                engine.SimulateDiskWriteFail = fault.Hit;

                var failure = Record.Exception(() => db.FileStorage.Upload("b", "b.bin", new MemoryStream(new byte[600000])));

                fault.Hits.Should().Be(1);
                failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
                Attached(failure, fault.Error);
            }
            file.Verify();
        }

        private static Exception Fail(LiteDatabase db, ILiteEngine engine, string owner, string statement, Fault fault, Exception input)
        {
            if (owner == "explicit")
            {
                db.BeginTrans().Should().BeTrue();
                db.GetCollection("rows").Insert(Row(9, 20000));
            }
            if (owner != "handle") return Record.Exception(() => Statement(db.GetCollection("rows"), statement, engine as SharedEngine, () => Core(engine), fault, input));

            var transaction = db.BeginTransaction();
            transaction.GetCollection("rows").Insert(Row(9, 20000));
            var failure = Record.Exception(() => Statement(transaction.GetCollection("rows"), statement, null, () => ((LiteTransaction)transaction).Storage, fault, input));
            transaction.State.Should().Be(LiteTransactionState.Failed);
            transaction.Dispose();
            return failure;
        }

        private static void Statement(ILiteCollection<BsonDocument> rows, string statement, SharedEngine shared, Func<LiteEngine> core, Fault fault, Exception input)
        {
            void Arm() { if (fault != null) core().SimulateDiskWriteFail = fault.Hit; }
            switch (statement)
            {
                case "insert": rows.Insert(Documents(Arm, Row(10, 20000), Row(1))); break;
                case "upsert": rows.Upsert(Documents(Arm, Row(10, 20000), Unique(11, 1))); break;
                case "update": rows.Update(Documents(Arm, Row(2, 20000), Unique(3, 1))); break;
                case "input": rows.Insert(Documents(Arm, Row(10, 20000), null, input)); break;
                case "ensure-index":
                    // Outside a transaction, a Shared connection opens its engine only inside the call.
                    if (core() != null) Arm();
                    SharedOwnershipEvents.CoreStage = (connection, opened, stage) =>
                    {
                        if (fault != null && ReferenceEquals(connection, shared) && stage == SharedOwnershipEvents.Opened)
                            opened.SimulateDiskWriteFail = fault.Hit;
                    };
                    try { rows.EnsureIndex("same", "$.same", unique: true); }
                    finally { SharedOwnershipEvents.CoreStage = null; }
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(statement));
            }
        }
    }
}
