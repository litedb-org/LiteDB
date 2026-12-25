using System;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>A refused call leaves a transaction handle active, and what ends the handle then fails.</summary>
    public partial class Issue2803_Tests
    {
        /// <summary>The commit is refused because a result is still open.</summary>
        private static Exception RefuseCommit(ILiteTransaction transaction)
        {
            var rows = transaction.GetCollection("rows");
            rows.Insert(Row(10, 20000));
            return Record.Exception(() =>
            {
                using var open = rows.FindAll().GetEnumerator();
                open.MoveNext();
                transaction.Commit();
            });
        }

        /// <summary>The handle has no using block of its own: the end of the database rolls it back.</summary>
        [Theory]
        [InlineData(false, null)]
        [InlineData(true, null)]
        [SharedLayouts(false)]
        [SharedLayouts(true)]
        public void Failed_rollback_of_a_closing_database_does_not_hide_a_refused_call(bool wentOn, bool? oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            var fault = new Fault(new IOException("injected rollback failure"));
            Exception first = null;

            var failure = Record.Exception(() =>
            {
                using var db = new LiteDatabase(oneFile == null ? (ILiteEngine)new LiteEngine(file.Settings()) : new SharedEngine(Sharing(file, oneFile.Value)));
                var transaction = db.BeginTransaction();
                first = RefuseCommit(transaction);
                if (wentOn) transaction.GetCollection("rows").Count().Should().Be(Rows + 1);
                ((LiteTransaction)transaction).Storage.SimulateDiskWriteFail = fault.Hit;
                if (!wentOn && first != null) throw first;
            });

            fault.Hits.Should().Be(1);
            first.Should().NotBeNull();
            if (wentOn) failure.Should().BeSameAs(fault.Error);
            else
            {
                failure.Should().BeSameAs(first);
                Attached(failure, fault.Error, "LiteDB.TransactionCleanupError");
            }
            file.Verify();
        }

        /// <summary>The call that fails is not one of the handle, which is still active.</summary>
        [Theory]
        [InlineData("handle", false, null)]
        [InlineData("database", false, null)]
        [InlineData("database", true, null)]
        [SharedLayouts("database", false)]
        public void Failed_rollback_of_a_handle_does_not_hide_the_error_of_a_call_beside_it(string end, bool wentOn, bool? oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            // A Shared statement beside the handle fails because it waits for it.
            using (var setup = new LiteDatabase(new LiteEngine(file.Settings()))) setup.Timeout = TimeSpan.FromSeconds(1);
            var fault = new Fault(new IOException("injected rollback failure"));
            Exception first = null;

            var failure = Record.Exception(() =>
            {
                using var db = new LiteDatabase(oneFile == null ? (ILiteEngine)new LiteEngine(file.Settings()) : new SharedEngine(Sharing(file, oneFile.Value)));
                var transaction = db.BeginTransaction();
                using var ended = end == "handle" ? transaction : null;
                transaction.GetCollection("rows").Insert(Row(10, 20000));
                // Either leaves the engine and the handle as they are.
                first = Record.Exception(() => db.Execute("SELECT { x: SUBSTRING('abc', 0, 99) } FROM $indexes").ToList());
                if (wentOn) db.GetCollection("rows").Count().Should().Be(Rows);
                ((LiteTransaction)transaction).Storage.SimulateDiskWriteFail = fault.Hit;
                if (!wentOn && first != null) throw first;
            });

            fault.Hits.Should().Be(1);
            first.Should().NotBeNull();
            failure.Should().BeSameAs(wentOn ? fault.Error : first);
            if (!wentOn) Attached(failure, fault.Error, "LiteDB.TransactionCleanupError");
            file.Verify();
        }

        private class Unfit { public int Id { get; set; } public int payload { get; set; } }

        private class Throws { public int Id { get; set; } public int Value => throw new InvalidOperationException("injected getter failure"); }

        /// <summary>The call fails in the client, before the engine sees it or behind it, or while a result is read on.</summary>
        [Theory]
        [InlineData("map", null)]
        [InlineData("map one", null)]
        [InlineData("insert", null)]
        [InlineData("insert id", null)]
        [InlineData("update", null)]
        [InlineData("update id", null)]
        [InlineData("upsert id", null)]
        [InlineData("sql", null)]
        [InlineData("sql reader", null)]
        [InlineData("min", null)]
        [InlineData("max", null)]
        [InlineData("later row", null)]
        [InlineData("begin", null)]
        [InlineData("rollback", null)]
        [InlineData("other database", null)]
        [InlineData("handle map", null)]
        [InlineData("handle insert", null)]
        [SharedLayouts("insert")]
        [SharedLayouts("sql")]
        [SharedLayouts("handle map")]
        [SharedLayouts("handle insert")]
        public void Failed_rollback_of_a_handle_does_not_hide_a_failure_in_the_client(string how, bool? oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            var fault = new Fault(new IOException("injected rollback failure"));
            Exception first = null;

            var failure = Record.Exception(() =>
            {
                using var engine = oneFile == null ? (ILiteEngine)new LiteEngine(file.Settings()) : new SharedEngine(Sharing(file, oneFile.Value));
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                using var other = new LiteDatabase(engine, disposeOnClose: false);
                using var transaction = db.BeginTransaction();
                transaction.GetCollection("rows").Insert(Row(10, 20000));
                // A failure of the handle's own code rolls it back at once.
                if (how.StartsWith("handle")) ((LiteTransaction)transaction).Storage.SimulateDiskWriteFail = fault.Hit;
                first = Record.Exception(() => Fail(how, db, other, transaction));
                if (fault.Hits == 0) ((LiteTransaction)transaction).Storage.SimulateDiskWriteFail = fault.Hit;
                if (first != null) throw first;
            });

            fault.Hits.Should().Be(1);
            first.Should().NotBeNull();
            failure.Should().BeSameAs(first);
            Attached(failure, fault.Error, "LiteDB.TransactionCleanupError");
            file.Verify();
        }

        /// <summary>A database opened from a connection string reaches the connection through a lease.</summary>
        [Fact]
        public void Failure_in_the_client_of_a_released_lease_stays_out_of_the_adopted_connection()
        {
            using var file = new Database(null);
            file.Seed();
            var text = new ConnectionString { Filename = file.Filename, Connection = ConnectionType.Shared, SharedOneFile = true, SharedLinger = 30000 };
            var fault = new Fault(new IOException("injected rollback failure"));
            Exception RollBack(LiteDatabase db, Func<Exception> call) => Record.Exception(() =>
            {
                using var transaction = db.BeginTransaction();
                transaction.GetCollection("rows").Insert(Row(10, 20000));
                var first = call();
                ((LiteTransaction)transaction).Storage.SimulateDiskWriteFail = fault.Hit;
                if (first != null) throw first;
            });
            Exception error = null, failure;
            var released = new LiteDatabase(text);
            released.GetCollection("rows").Count().Should().Be(Rows);
            released.Dispose();

            using (var db = new LiteDatabase(text))
            {
                static object Connection(LiteDatabase database) => SharedConnectionLease.Unwrap((ILiteEngine)Field(database, "_engine"));
                Connection(db).Should().BeSameAs(Connection(released));
                failure = RollBack(db, () => { Record.Exception(() => released.Execute("SELECT $ FROM rows")).Should().NotBeNull(); return null; });
            }
            failure.Should().BeSameAs(fault.Error);

            using (var db = new LiteDatabase(text))
                failure = RollBack(db, () => error = Record.Exception(() => db.GetCollection<Throws>("rows").Insert(new Throws())));
            error.Should().NotBeNull();
            failure.Should().BeSameAs(error);
            Attached(failure, fault.Error, "LiteDB.TransactionCleanupError");
        }

        private static void Fail(string how, LiteDatabase db, LiteDatabase other, ILiteTransaction transaction)
        {
            const string bad = "SELECT { x: SUBSTRING('abc', 0, 99) } FROM $indexes";
            var throws = db.GetCollection<Throws>("rows");
            switch (how)
            {
                case "map": db.GetCollection<Unfit>("rows").FindAll().ToList(); break;
                case "map one": db.GetCollection<Unfit>("rows").FindById(1); break;
                case "insert": throws.Insert(new Throws()); break;
                case "insert id": throws.Insert(1, new Throws()); break;
                case "update": throws.Update(new Throws()); break;
                case "update id": throws.Update(1, new Throws()); break;
                case "upsert id": throws.Upsert(1, new Throws()); break;
                case "sql": db.Execute("SELECT $ FROM rows WHERE ("); break;
                case "sql reader": db.Execute(new StringReader("SELECT $ FROM rows WHERE (")); break;
                case "min": db.GetCollection<Unfit>("rows").Min(row => row.payload); break;
                case "max": db.GetCollection<Unfit>("rows").Max(row => row.payload); break;
                case "later row": db.Execute("SELECT { x: SUBSTRING('ab', 0, _id) } FROM rows ORDER BY _id").ToList(); break;
                case "begin": while (true) db.BeginTransaction();
                case "rollback":
                    try { db.Execute(bad).ToList(); }
                    catch (Exception) { db.Rollback(); throw; }
                    break;
                case "other database": other.Execute(bad).ToList(); break;
                case "handle map": transaction.GetCollection<Unfit>("rows").FindAll().ToList(); break;
                case "handle insert": transaction.GetCollection<Throws>("rows").Insert(new Throws()); break;
            }
        }

        /// <summary>The caller has handled the first error once something else worked: the rollback's is the next one.</summary>
        [Theory]
        [InlineData("insert")]
        [InlineData("read on")]
        [InlineData("begin")]
        public void Failed_rollback_of_a_handle_is_reported_after_a_later_success(string later)
        {
            using var file = new Database(null);
            file.Seed();
            var fault = new Fault(new IOException("injected rollback failure"));
            Exception handled = null;

            var failure = Record.Exception(() =>
            {
                using var db = new LiteDatabase(new LiteEngine(file.Settings()));
                using var open = db.Execute("SELECT $ FROM rows");
                using var transaction = db.BeginTransaction();
                transaction.GetCollection("rows").Insert(Row(10, 20000));
                handled = Record.Exception(() => db.Execute("SELECT { x: SUBSTRING('abc', 0, 99) } FROM $indexes").ToList());
                if (later == "insert") db.GetCollection("others").Insert(Row(1));
                else if (later == "read on") open.Read().Should().BeTrue();
                else db.BeginTransaction().Dispose();
                ((LiteTransaction)transaction).Storage.SimulateDiskWriteFail = fault.Hit;
            });

            handled.Should().NotBeNull();
            handled.Data.Count.Should().Be(0);
            failure.Should().BeSameAs(fault.Error);
        }

        /// <summary>Two handles had a refused call: the later error is the one on its way.</summary>
        [Fact]
        public void Failed_rollback_is_attached_to_the_last_refused_call()
        {
            using var file = new Database(null);
            file.Seed();
            var fault = new Fault(new IOException("injected rollback failure"));
            Exception handled = null, first = null;

            var failure = Record.Exception(() =>
            {
                using var db = new LiteDatabase(new LiteEngine(file.Settings()));
                var a = db.BeginTransaction();
                var b = db.BeginTransaction();
                handled = RefuseCommit(a);
                first = Record.Exception(() => b.GetCollection("$dump").Query().ToList());
                ((LiteTransaction)a).Storage.SimulateDiskWriteFail = fault.Hit;
                if (first != null) throw first;
            });

            fault.Hits.Should().BeGreaterThan(0);
            failure.Should().BeSameAs(first).And.NotBeSameAs(handled);
            Attached(failure, fault.Error, "LiteDB.TransactionCleanupError");
            handled.Data.Count.Should().Be(0);
        }

        /// <summary>The caller has to hear that a Shared connection could not be closed, also when a rollback failed before.</summary>
        [Theory]
        [SharedLayouts]
        public void Failed_close_of_a_connection_is_reported_after_a_failed_rollback(bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            var fault = new Fault(new IOException("injected rollback failure"));
            var close = new IOException("injected close failure");
            var engine = new SharedEngine(Sharing(file, oneFile));
            var db = new LiteDatabase(engine);
            var transaction = db.BeginTransaction();
            RefuseCommit(transaction).Should().NotBeNull();
            ((LiteTransaction)transaction).Storage.SimulateDiskWriteFail = fault.Hit;
            engine.OwnershipStage = stage => { if (stage == "before-connection-close") throw close; };

            var failure = Record.Exception(() => db.Dispose());

            engine.OwnershipStage = null;
            failure.Should().BeSameAs(fault.Error);
            Attached(failure, close, "LiteDB.EngineDisposeError");
        }

        /// <summary>A commit in a loop over a result of the handle is refused, and the engine stops before the loop ends.</summary>
        [Theory]
        [InlineData(null)]
        [SharedLayouts]
        public void End_of_a_result_of_a_stopped_handle_does_not_hide_a_refused_call(bool? oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            using (var engine = oneFile == null ? (ILiteEngine)new LiteEngine(file.Settings()) : new SharedEngine(Sharing(file, oneFile.Value)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var transaction = db.BeginTransaction();
                Exception first = null;

                var failure = Record.Exception(() =>
                {
                    foreach (var row in transaction.GetCollection("rows").FindAll())
                    {
                        first = Record.Exception(() => transaction.Commit());
                        ((EngineState)Field(((LiteTransaction)transaction).Storage, "_state")).Stop(new IOException("injected failure of another thread"));
                        if (first != null) throw first;
                    }
                });

                first.Should().NotBeNull();
                failure.Should().BeSameAs(first);
                failure.Data["LiteDB.TransactionCleanupError"].Should().NotBeNull();
                Record.Exception(() => transaction.Dispose());
            }
            file.Verify();
        }

        /// <summary>The reader of a handle passes damage on to the reader that it has closed.</summary>
        [Fact]
        public void Reader_of_a_handle_tells_the_engine_of_damage()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = new MemoryStream() });
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            var reader = new TransactionReader(null, engine.Query("rows", new Query()));
            reader.Close();

            ((LiteDB.Utils.IEndedReader)reader).StopOnDamage(LiteException.InvalidDatafileState("injected damage"));

            Record.Exception(() => engine.Insert("rows", new[] { Row(2) }, BsonAutoId.Int32)).Should().NotBeNull("the engine stopped");
        }

        /// <summary>The first compact write of an old file fails, and then the end of its structural fence.</summary>
        [Theory]
        [SharedLayouts]
        public void Failed_promotion_of_the_file_format_is_what_the_caller_sees(bool oneFile)
        {
            using var file = new Database(null);
            var legacy = file.Settings();
            legacy.CompactStorage = CompactStorageMode.Legacy;
            using (var old = new LiteEngine(legacy)) old.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            var first = new IOException("injected header failure");
            using var engine = new SharedEngine(Sharing(file, oneFile));
            var hits = 0;
            EngineState.SimulateProcessCrash = stage =>
            {
                if (stage != "promotion-before-header-write") return;
                hits++;
                throw first;
            };
            Exception failure;
            try { failure = Record.Exception(() => engine.Insert("rows", new[] { Compact(2) }, BsonAutoId.Int32)); }
            finally { EngineState.SimulateProcessCrash = null; }

            hits.Should().Be(1);
            failure.Should().BeSameAs(first);
            engine.Insert("rows", new[] { Compact(3) }, BsonAutoId.Int32).Should().Be(1);

            // Field names that are worth a schema.
            static BsonDocument Compact(int id) => new BsonDocument
            {
                ["_id"] = id, ["longRepeatedFieldName"] = id, ["anotherLongRepeatedFieldName"] = "payload",
                ["nestedDocument"] = new BsonDocument { ["longNestedFieldName"] = id, ["anotherNestedFieldName"] = true },
                ["arrayValues"] = new BsonArray(Enumerable.Range(1, 30).Select(x => new BsonValue(x)))
            };
        }

        /// <summary>The rollback works, but another failure stops the core before the handle gives it back.</summary>
        [Theory]
        [SharedLayouts]
        public void Failed_release_of_a_disposed_handle_does_not_hide_a_refused_call(bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            var release = new IOException("injected close failure");
            Exception first = null, failure;
            using (var engine = new SharedEngine(Sharing(file, oneFile)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                try
                {
                    failure = Record.Exception(() =>
                    {
                        using var transaction = db.BeginTransaction();
                        first = RefuseCommit(transaction);
                        EngineState.SimulateProcessCrash = stage =>
                        {
                            if (stage == "handle-after-release") ((EngineState)Field(Core(engine), "_state")).Stop(new IOException("injected failure of another thread"));
                        };
                        engine.OwnershipStage = stage => { if (stage == "core-closed") throw release; };
                        if (first != null) throw first;
                    });
                }
                finally
                {
                    EngineState.SimulateProcessCrash = null;
                    engine.OwnershipStage = null;
                }
            }

            first.Should().NotBeNull();
            failure.Should().BeSameAs(first);
            Attached(failure, release, ReleaseKey);
            file.Verify();
        }
    }
}
