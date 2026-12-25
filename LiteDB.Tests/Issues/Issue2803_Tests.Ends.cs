using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>When the failed end of a result is news again, and which of two failed ends is thrown.</summary>
    public partial class Issue2803_Tests
    {
        /// <summary>A call in a loop over a result of a Direct database fails, and then the end of that result.</summary>
        [Theory]
        [InlineData("insert")]
        [InlineData("map")]
        [InlineData("handled")]
        public void Failed_end_of_a_direct_result_does_not_hide_the_error_of_a_call(string call)
        {
            using var file = new Database(null);
            file.Seed();
            var release = new InvalidOperationException("injected end of the source");
            Exception first = null;
            using var engine = new LiteEngine(file.Settings());
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            RegisterEndless(engine, "$endless", release);

            var failure = Record.Exception(() =>
            {
                foreach (var row in db.GetCollection("$endless").FindAll())
                {
                    if (call == "map") first = Record.Exception(() => db.GetCollection<Unfit>("rows").FindAll().ToList());
                    else first = Record.Exception(() => db.GetCollection("rows").Insert(Row(1)));
                    if (call != "handled") throw first;
                    db.GetCollection("rows").Count().Should().Be(Rows);
                    break;
                }
            });

            first.Should().BeOfType<LiteException>();
            failure.Should().BeSameAs(call == "handled" ? release : first);
            if (call == "handled") first.Data.Count.Should().Be(0);
            else Attached(first, release, "LiteDB.QueryRelease");
        }

        /// <summary>The end of a result finds damage, which is only attached to the error of a call: the engine stops all the same.</summary>
        [Fact]
        public void Damage_at_the_end_of_a_direct_result_stops_the_engine_behind_a_failed_call()
        {
            using var file = new Database(null);
            file.Seed();
            var damage = LiteException.InvalidDatafileState("injected damage");
            using var engine = new LiteEngine(file.Settings());
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            RegisterEndless(engine, "$endless", damage);

            var failure = Record.Exception(() =>
            {
                foreach (var row in db.GetCollection("$endless").FindAll()) db.GetCollection("rows").Insert(Row(1));
            });

            failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
            Attached(failure, damage, "LiteDB.QueryRelease");
            Record.Exception(() => db.GetCollection("rows").Insert(Row(3000))).Should().NotBeNull("the engine stopped");
        }

        private static void RegisterEndless(LiteEngine engine, string name, Exception release)
        {
            IEnumerable<BsonDocument> Endless()
            {
                try { for (var id = 1; ; id++) yield return Row(id); }
                finally { throw release; }
            }
            engine.RegisterSystemCollection(name, () => Endless());
        }

        /// <summary>The first error is that of the end of a result, or of a call of a closed database.</summary>
        [Theory]
        [InlineData("result")]
        [InlineData("handle")]
        [InlineData("closed")]
        public void Failed_end_around_a_failed_end_does_not_hide_it(string around)
        {
            using var file = new Database(null);
            file.Seed();
            var first = new InvalidOperationException("injected first end");
            var second = new InvalidOperationException("injected second end");
            var fault = new Fault(second);
            using var engine = new LiteEngine(file.Settings());
            RegisterEndless(engine, "$first", first);
            RegisterEndless(engine, "$second", second);

            var failure = Record.Exception(() =>
            {
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                using var transaction = around == "handle" ? db.BeginTransaction() : null;
                transaction?.GetCollection("rows").Insert(Row(10, 20000));
                using var outer = around == "handle" ? null : db.Execute("SELECT $ FROM $second");
                using var inner = around == "closed" ? null : db.Execute("SELECT $ FROM $first");
                if (transaction != null) ((LiteTransaction)transaction).Storage.SimulateDiskWriteFail = fault.Hit;
                if (around != "closed") return;
                db.Dispose();
                db.GetCollection("rows").Count();
            });

            if (around == "closed") failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            else failure.Should().BeSameAs(first);
            Attached(failure, second, around == "handle" ? "LiteDB.TransactionCleanupError" : "LiteDB.QueryRelease");
        }

        /// <summary>The same for two results of a Shared connection.</summary>
        [Theory]
        [SharedLayouts(false)]
        [SharedLayouts(true)]
        public void Failed_end_of_a_shared_result_does_not_hide_what_happened_inside(bool map, bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var release = new IOException("injected close failure");
            Exception first = new IOException("injected first end");
            using var db = new LiteDatabase(new SharedEngine(Sharing(file, oneFile)));

            var failure = Record.Exception(() =>
            {
                using var open = db.Execute("SELECT $ FROM large");
                open.Read().Should().BeTrue();
                FailEnd((IBsonDataReader)Field(open, "_inner"), release);
                if (map)
                {
                    // A small result, which was read at once.
                    first = Record.Exception(() => db.GetCollection<Unfit>("rows").FindAll().ToList());
                    throw first;
                }
                using var inner = db.Execute("SELECT $ FROM large");
                inner.Read().Should().BeTrue();
                FailEnd((IBsonDataReader)Field(inner, "_inner"), first);
            });

            failure.Should().BeSameAs(first);
            Attached(first, release, ReleaseKey);
        }

        /// <summary>A callback of the mapper handles an error of its own call: the failed end belongs to the error of the callback.</summary>
        [Fact]
        public void Failed_end_is_attached_to_the_error_that_the_caller_gets()
        {
            using var file = new Database(null);
            file.Seed();
            var release = new InvalidOperationException("injected end");
            var first = new InvalidOperationException("injected callback failure");
            Exception handled = null;
            using var engine = new LiteEngine(file.Settings());
            RegisterEndless(engine, "$endless", release);
            LiteDatabase db = null;
            var mapper = new BsonMapper();
            mapper.RegisterType<Throws>(value => throw first, value =>
            {
                handled = Record.Exception(() => db.GetCollection("rows").Insert(Row(1)));
                throw first;
            });
            db = new LiteDatabase(engine, mapper, disposeOnClose: false);
            using (db)
            {
                var failure = Record.Exception(() => db.GetCollection<Throws>("$endless").FindAll().ToList());

                failure.Should().BeSameAs(first);
                Attached(first, release, "LiteDB.QueryRelease");
                handled.Should().NotBeNull();
                handled.Data.Count.Should().Be(0);
            }
        }

        /// <summary>The same on a Shared connection, whose result ends with a failed close, for a document that does not fit.</summary>
        [Theory]
        [SharedLayouts]
        public void Failed_end_of_a_shared_result_does_not_hide_that_a_document_does_not_fit(bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var release = new IOException("injected close failure");
            Exception first = null;
            var closes = 0;
            using var engine = new SharedEngine(Sharing(file, oneFile));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.BeginTrans().Should().BeTrue();

            var failure = Record.Exception(() =>
            {
                foreach (var row in db.GetCollection("large").FindAll())
                {
                    first = Record.Exception(() => db.GetCollection<Unfit>("rows").FindAll().ToList());
                    // An engine that stopped is closed when its result ends.
                    ((EngineState)Field(Core(engine), "_state")).Stop(new IOException("injected failure of another thread"));
                    engine.OwnershipStage = stage => { if (stage == "core-closed" && Interlocked.Increment(ref closes) == 1) throw release; };
                    throw first;
                }
            });

            engine.OwnershipStage = null;
            closes.Should().BeGreaterThan(0);
            failure.Should().BeSameAs(first);
            Attached(first, release, ReleaseKey);
        }

        /// <summary>The end of a result that streams from a snapshot fails.</summary>
        private static void FailEnd(IBsonDataReader reader, Exception release)
        {
            var cleanup = Field(reader, "_cleanup");
            var end = cleanup.GetType().GetField("_release", BindingFlags.Instance | BindingFlags.NonPublic);
            var original = (Action)end.GetValue(cleanup);
            end.SetValue(cleanup, (Action)(() => { original(); throw release; }));
        }

        /// <summary>An error of one thread does not take the place of another thread's, as when a full disk fails both.</summary>
        [Theory]
        [SharedLayouts]
        public void Failed_call_of_another_thread_does_not_hide_the_error_of_this_one(bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var release = new IOException("injected release failure");
            using var engine = new SharedEngine(Sharing(file, oneFile));
            Exception inner = null;

            var failure = Record.Exception(() =>
            {
                using var reader = engine.Query("large", new Query());
                reader.Read().Should().BeTrue();
                FailEnd(reader, release);
                inner = Record.Exception(() => engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32));
                OnAnotherThread(() => Record.Exception(() => engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32)).Should().NotBeNull());
                if (inner != null) throw inner;
            });

            inner.Should().NotBeNull();
            failure.Should().BeSameAs(inner);
            Attached(failure, release, ReleaseKey);
        }

        /// <summary>The caller handled an error and went on, with whatever succeeded next: the failed end is thrown.</summary>
        [Theory]
        [SharedLayouts("call after a failed read")]
        [SharedLayouts("row of a small result")]
        [SharedLayouts("end of a small result")]
        [SharedLayouts("nested call")]
        public void Failed_end_of_a_result_is_thrown_after_a_success(string success, bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var release = new IOException("injected release failure");
            var settings = Sharing(file, oneFile);
            // A small result is only buffered without a transform.
            if (success == "call after a failed read") settings.ReadTransform = (collection, value) =>
                collection == "large" && value["_id"] == 200 ? throw new FormatException("the transform failed") : value;
            using var engine = new SharedEngine(settings);
            Exception ended = null;
            void Fail() => Record.Exception(() => engine.Update("rows", new[] { Unique(1, 2) })).Should().NotBeNull();
            IEnumerable<BsonDocument> Body()
            {
                var reader = engine.Query("large", new Query { ForUpdate = success == "nested call" });
                reader.Read().Should().BeTrue();
                using var small = engine.Query("rows", new Query());
                for (var i = 0; success == "end of a small result" && i < Rows; i++) small.Read().Should().BeTrue();
                if (success == "call after a failed read")
                {
                    Record.Exception(() => { while (reader.Read()) { } }).Should().BeOfType<FormatException>();
                    engine.Insert("rows", new[] { Row(20) }, BsonAutoId.Int32).Should().Be(1);
                }
                else
                {
                    Fail();
                    if (success == "nested call") engine.Query("rows", new Query()).Dispose();
                    else small.Read().Should().Be(success == "row of a small result");
                }
                if (success == "nested call") engine.OwnershipStage = stage => { if (stage == "result-reconciled") throw release; };
                else FailEnd(reader, release);
                ended = Record.Exception(() => reader.Dispose());
                engine.OwnershipStage = null;
                yield break;
            }

            // The failed nested statement ended the transaction of this one, too.
            if (success == "nested call") Record.Exception(() => engine.Insert("other", Body(), BsonAutoId.Int32)).Should().NotBeNull();
            else Body().ToList();

            ended.Should().BeSameAs(release);
        }

        /// <summary>The same for a statement and commit of a transaction handle.</summary>
        [Fact]
        public void Failed_end_of_a_result_is_thrown_after_a_success_of_a_transaction_handle()
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var release = new LiteException(0, "injected open failure of the cleanup");
            using var engine = new SharedEngine(Sharing(file, false));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var reader = engine.Query("large", new Query());
            reader.Read().Should().BeTrue();
            db.GetCollection("rows").Insert(Row(20));
            using var bad = engine.Query("rows", BadRow());
            using var transaction = db.BeginTransaction();
            Record.Exception(() => { while (bad.Read()) { } }).Should().NotBeNull();
            transaction.GetCollection("rows").Insert(Row(21));
            transaction.Commit();
            engine.SimulateOpenEngine = () => throw release;

            var ended = Record.Exception(() => reader.Dispose());

            engine.SimulateOpenEngine = null;
            ended.Should().BeSameAs(release);
        }

        /// <summary>The same for a caller that went on behind a document that could not be mapped.</summary>
        [Fact]
        public void Failed_end_of_a_query_is_thrown_when_the_caller_read_on()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("aged").Insert(Enumerable.Range(1, 5).Select(id =>
                new BsonDocument { ["_id"] = id, ["Age"] = id == 2 ? (BsonValue)"bad" : id }));
            var release = new InvalidOperationException("injected release failure");
            var rows = db.GetCollection<Aged>("aged").FindAll().GetEnumerator();
            rows.MoveNext().Should().BeTrue();
            Record.Exception(() => rows.MoveNext()).Should().NotBeNull();
            rows.MoveNext().Should().BeTrue();
            FailRelease(engine, release);

            Record.Exception(() => rows.Dispose()).Should().BeSameAs(release);

            rows.MoveNext().Should().BeFalse("it does not start again");
            rows.Current.Should().BeNull();
        }

        /// <summary>A transform fails, and then the source of the result finds damage: the engine stops.</summary>
        [Fact]
        public void Damage_found_at_the_end_of_a_failed_result_stops_the_engine()
        {
            var first = new FormatException("the transform failed");
            var damage = LiteException.InvalidDatafileState("injected damage");
            using var engine = new LiteEngine(new EngineSettings
            {
                DataStream = new MemoryStream(), LogStream = new MemoryStream(),
                ReadTransform = (collection, value) => collection == "$source" && value["_id"] == 2 ? throw first : value
            });
            IEnumerable<BsonDocument> Source()
            {
                try { for (var i = 1; ; i++) yield return Row(i); }
                finally { throw damage; }
            }
            engine.RegisterSystemCollection("$source", () => Source());

            var failure = Record.Exception(() =>
            {
                using var reader = engine.Query("$source", new Query());
                while (reader.Read()) { }
            });

            failure.Should().BeSameAs(first);
            Attached(failure, damage, QueryKey);
            Record.Exception(() => engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32)).Should().NotBeNull("the engine stopped");
        }

        /// <summary>Later calls name what stopped the engine first, not the failure of the cleanup behind it.</summary>
        [Fact]
        public void Engine_that_a_failed_query_stopped_names_the_first_error()
        {
            var first = new IOException("injected first failure");
            var release = new IOException("injected release failure");
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = new MemoryStream() });
            engine.RegisterSystemCollection("$source", () => throw first);
            FailRelease(engine, release);

            var failure = Record.Exception(() => engine.Query("$source", new Query()));

            failure.Should().BeSameAs(first);
            Attached(failure, release, QueryKey);
            Record.Exception(() => engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32))
                .ToString().Should().Contain(first.Message).And.NotContain(release.Message);
        }

        /// <summary>The result of a group cannot be made: the rest of the group is not read, so that nothing of it can hide why.</summary>
        [Theory]
        [InlineData("SELECT { a: SUBSTRING(FIRST(*.payload), 777, 1) } FROM rows WHERE SUBSTRING($.w, 0, 3) = 'abc' GROUP BY $.same")]
        [InlineData("SELECT { a: 1 } FROM rows WHERE SUBSTRING($.w, 0, 3) = 'abc' GROUP BY $.same HAVING SUBSTRING(FIRST(*.payload), 777, 1) = 'a'")]
        public void Failed_group_is_not_read_to_its_end(string sql)
        {
            string Fail(bool bad)
            {
                using var db = new LiteDatabase(new MemoryStream());
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("same", "$.same");
                for (var id = 1; id <= 3; id++)
                {
                    var row = Row(id);
                    row["w"] = bad && id > 1 ? "x" : "abcd";
                    rows.Insert(row);
                }
                var failure = Record.Exception(() => { using var reader = db.Execute(sql); while (reader.Read()) { } });
                failure.Should().NotBeNull();
                rows.Count().Should().Be(3);
                return failure.Message;
            }

            Fail(true).Should().Be(Fail(false));
        }

        /// <summary>A statement succeeds, the close of the engine fails, and then the release of the mutex.</summary>
        [Fact]
        public void Failed_release_does_not_hide_that_the_engine_could_not_be_closed()
        {
            using var file = new Database(null);
            file.Seed();
            var first = new IOException("injected close failure");
            var release = new IOException("injected release failure");
            using var engine = new SharedEngine(Sharing(file, false));
            var closes = 0;
            engine.OwnershipStage = stage => { if (stage == "core-closed" && closes++ == 0) throw first; };

            var failure = WithFailingRelease(release, () => engine.Insert("rows", new[] { Row(20) }, BsonAutoId.Int32));
            engine.OwnershipStage = null;

            failure.Should().BeSameAs(first);
            Attached(failure, release, ReleaseKey);
        }

        /// <summary>The commit of a handle succeeds, and then two cleanups fail.</summary>
        [Theory]
        [SharedLayouts]
        public void Commit_of_a_transaction_handle_reports_the_first_of_two_failed_cleanups(bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            var first = new IOException("injected first failure");
            var second = new IOException("injected close failure");
            using (var engine = new SharedEngine(Sharing(file, oneFile)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var transaction = db.BeginTransaction();
                transaction.GetCollection("rows").Insert(Row(20));
                EngineState.SimulateProcessCrash = stage =>
                {
                    if (stage != "handle-before-release") return;
                    ((EngineState)Field(Core(engine), "_state")).Stop(first);
                    throw first;
                };
                engine.OwnershipStage = stage => { if (stage == "core-closed") throw second; };
                Exception failure;
                try { failure = Record.Exception(() => transaction.Commit()); }
                finally
                {
                    EngineState.SimulateProcessCrash = null;
                    engine.OwnershipStage = null;
                }

                failure.Should().BeSameAs(first);
                Attached(failure, second, ReleaseKey);
            }
            file.Verify(20);
        }

#if NET8_0_OR_GREATER
        /// <summary>The holder of a tenure cannot close the engine, and then cannot give back its place.</summary>
        [OneFileFact]
        public void Failed_release_of_a_tenure_does_not_hide_that_the_engine_could_not_be_closed()
        {
            using var file = new Database(null);
            file.Seed();
            var first = new IOException("injected close failure");
            var release = new IOException("injected release failure");
            var engine = new SharedEngine(Sharing(file, true));
            engine.BeginTrans().Should().BeTrue();
            engine.Insert("rows", new[] { Row(20) }, BsonAutoId.Int32);
            int closes = 0, releases = 0;
            engine.OwnershipStage = stage => { if (stage == "core-closed" && closes++ == 0) throw first; };
            SharedMutexPin.TenureReleaseStage = () => { if (releases++ == 0) throw release; };
            Exception failure;
            try { failure = Record.Exception(() => engine.Dispose()); }
            finally
            {
                SharedMutexPin.TenureReleaseStage = null;
                engine.OwnershipStage = null;
            }

            failure.Should().BeSameAs(first);
            Attached(failure, release, ReleaseKey);
        }
#endif
    }
}
