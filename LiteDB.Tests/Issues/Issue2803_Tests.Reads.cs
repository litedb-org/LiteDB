using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>Errors of a read, and of calls inside or beside one, when the end of a result fails too.</summary>
    public partial class Issue2803_Tests
    {
        /// <summary>A database that is closed refuses a call while a result of its engine is still open, and that cannot be ended.</summary>
        [Theory]
        [InlineData(false, false, null)]
        [InlineData(true, false, null)]
        [SharedLayouts(false, false)]
        [SharedLayouts(true, false)]
        [SharedLayouts(false, true)]
        [SharedLayouts(true, true)]
        public void Failed_end_does_not_hide_that_the_database_was_closed(bool begin, bool lease, bool? oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var release = new IOException("injected end");
            using var engine = oneFile == null ? (ILiteEngine)new LiteEngine(file.Settings()) : new SharedEngine(Sharing(file, oneFile.Value));
            if (engine is LiteEngine direct) RegisterEndless(direct, "$endless", release);
            Exception first = null;

            var failure = Record.Exception(() =>
            {
                // A connection string opens the database through a lease.
                var db = lease
                    ? new LiteDatabase(new ConnectionString { Filename = file.Filename, Connection = ConnectionType.Shared, SharedOneFile = oneFile.Value })
                    : new LiteDatabase(engine, disposeOnClose: false);
                using var open = db.Execute(oneFile == null ? "SELECT $ FROM $endless" : "SELECT $ FROM large");
                open.Read().Should().BeTrue();
                if (oneFile != null) FailEnd((IBsonDataReader)Field(open, "_inner"), release);
                db.Dispose();
                first = Record.Exception(() => { if (begin) db.BeginTransaction(); else db.GetCollection("rows").Count(); });
                if (first != null) throw first;
            });

            first.Should().NotBeNull();
            failure.Should().BeSameAs(first);
            Attached(first, release, oneFile == null ? "LiteDB.QueryRelease" : ReleaseKey);
        }

        /// <summary>A small result could not be ended, and its caller stops before its bad row: that comes first.</summary>
        [Theory]
        [SharedLayouts]
        public void Failed_end_of_a_small_result_is_not_hidden_by_that_of_another_one(bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var first = new IOException("injected first end");
            var second = new IOException("injected second end");
            using var engine = new SharedEngine(Sharing(file, oneFile));

            var failure = Record.Exception(() =>
            {
                using var outer = engine.Query("large", new Query());
                outer.Read().Should().BeTrue();
                FailEnd(outer, second);
                using var small = engine.Query("rows", BadRow(true));
                ((LiteDB.Client.Shared.BufferedDataReader)small).TakeEnd(first).Should().BeTrue();
                small.Read().Should().BeTrue();
            });

            failure.Should().BeSameAs(first);
            Attached(first, second, ReleaseKey);
        }

        private class Aged
        {
            public int Id { get; set; }
            public int Age { get; set; }
        }

        /// <summary>A caller that drives the enumerator can leave out what cannot be mapped, as before.</summary>
        [Theory]
        [InlineData("find")]
        [InlineData("query")]
        [InlineData("select")]
        public void Reading_goes_on_behind_a_document_that_could_not_be_mapped(string read)
        {
            using var db = new LiteDatabase(new MemoryStream());
            db.GetCollection("aged").Insert(Enumerable.Range(1, 5).Select(id =>
                new BsonDocument { ["_id"] = id, ["Age"] = id == 2 ? (BsonValue)"bad" : id }));
            var aged = db.GetCollection<Aged>("aged");
            var results = read == "find" ? aged.FindAll().Select(x => x.Age) :
                read == "query" ? aged.Query().ToEnumerable().Select(x => x.Age) : aged.Query().Select(x => x.Age).ToEnumerable();

            var ages = new List<int>();
            var failed = 0;
            using (var rows = results.GetEnumerator())
            {
                while (true)
                {
                    try
                    {
                        if (!rows.MoveNext()) break;
                        ages.Add(rows.Current);
                    }
                    catch (Exception)
                    {
                        (++failed).Should().Be(1);
                    }
                }
            }

            ages.Should().Equal(1, 3, 4, 5);
            failed.Should().Be(1);
        }

        /// <summary>The statement fails, and then the end of its input: the first error is thrown. Damage that the query of an export finds
        /// stops the engine; what the caller's own documents throw does not.</summary>
        [Theory]
        [InlineData("insert")]
        [InlineData("update")]
        [InlineData("upsert")]
        [InlineData("delete")]
        [InlineData("export")]
        public void Damage_reported_at_the_end_of_the_input_is_attached_to_the_first_error(string statement)
        {
            var export = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("n") + ".json").Replace('\\', '/');
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = new MemoryStream() });
            engine.EnsureIndex("rows", "key", "$.key", true);
            engine.Insert("rows", new[] { Row(1), Row(2) }, BsonAutoId.Int32);
            var damage = LiteException.InvalidDatafileState("injected damage");
            IEnumerable<T> Input<T>(T item)
            {
                try { yield return item; }
                finally { throw damage; }
            }

            Exception failure;
            if (statement == "insert") failure = Record.Exception(() => engine.Insert("rows", Input(Row(1)), BsonAutoId.Int32));
            else if (statement == "update") failure = Record.Exception(() => engine.Update("rows", Input(Unique(1, 2))));
            else if (statement == "upsert") failure = Record.Exception(() => engine.Upsert("rows", Input(Unique(1, 2)), BsonAutoId.Int32));
            else if (statement == "delete") failure = Record.Exception(() => engine.Delete("rows", Input<BsonValue>(null)));
            else
            {
                var restore = FailRelease(engine, damage);
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                failure = Record.Exception(() => db.Execute("SELECT $ INTO $file({ format: 'json', encoding: 'none', filename: '" + export + "' }) FROM rows"));
                restore().Should().BeGreaterThan(0);
                failure.Should().BeOfType<ArgumentException>("there is no such encoding");
                File.Delete(export);
            }

            failure.Should().NotBeNull().And.NotBeSameAs(damage);
            Attached(failure, damage, statement == "export" ? "LiteDB.QueryRelease" : "LiteDB.InputRelease");
            var next = Record.Exception(() => engine.Insert("rows", new[] { Row(3) }, BsonAutoId.Int32));
            if (statement == "export") next.Should().NotBeNull("the engine stopped");
            else next.Should().BeNull("the documents are code of the caller, which says nothing about the files");
        }

#if NET8_0_OR_GREATER
        /// <summary>The caller has the close error of the stopped engine already, and went on: the end of an old result is quiet.</summary>
        [OneFileFact]
        public void Close_error_that_a_call_reported_is_not_thrown_again()
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var release = new IOException("injected close failure");
            using (var engine = new SharedEngine(Sharing(file, true)))
            {
                var closes = 0;
                var reader = engine.Query("large", new Query { ForUpdate = true });
                reader.Read().Should().BeTrue();
                Core(engine).SimulateDiskWriteFail = _ => throw new IOException("disk full");
                engine.OwnershipStage = stage => { if (stage == "core-closed" && closes++ == 0) throw release; };

                var failure = Record.Exception(() => engine.Insert("rows", new[] { Row(20) }, BsonAutoId.Int32));

                engine.OwnershipStage = null;
                failure.Message.Should().Contain("disk full");
                Attached(failure, release, ReleaseKey);
                engine.Insert("rows", new[] { Row(21) }, BsonAutoId.Int32).Should().Be(1);
                Record.Exception(() => reader.Dispose()).Should().BeNull();
                engine.DropCollection("large");
            }
            file.Verify(21);
        }
#endif

        /// <summary>Reading an inner result fails, and then the end of the outer one.</summary>
        [Theory]
        [SharedLayouts("streamed")]
        [SharedLayouts("buffered")]
        public void Failed_end_of_an_outer_result_does_not_hide_the_failed_read_of_an_inner_one(string kind, bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var release = new IOException("injected release failure");
            var settings = Sharing(file, oneFile);
            if (kind == "streamed") settings.ReadTransform = (collection, value) =>
                collection == "rows" && value["_id"] == 3 ? throw new FormatException("the transform failed") : value;
            using var engine = new SharedEngine(settings);
            Exception inner = null;

            var failure = Record.Exception(() =>
            {
                using var outer = engine.Query("large", new Query { ForUpdate = true });
                outer.Read().Should().BeTrue();
                engine.OwnershipStage = stage => { if (stage == "result-reconciled") throw release; };
                using var rows = engine.Query("rows", BadRow(kind == "buffered"));
                rows.Read().Should().BeTrue();
                rows.Read().Should().BeTrue();
                inner = Record.Exception(() => rows.Read());
                if (inner != null) throw inner;
            });
            engine.OwnershipStage = null;

            inner.Should().NotBeNull();
            failure.Should().BeSameAs(inner);
            Attached(failure, release, ReleaseKey);
        }

        // Its third row cannot be made.
        private static Query BadRow(bool bad = true)
        {
            var query = new Query();
            if (bad) query.Select = BsonExpression.Create("{ _id, x: SUBSTRING('abc', 0, IIF(_id = 3, 99, 1)) }");
            return query;
        }

        /// <summary>A small result is read at once: the rows before the bad one and its error are the result, not the end of the query.</summary>
        [Theory]
        [InlineData(false, true)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(true, false)]
        public void Failed_end_of_a_buffered_query_is_attached_to_the_bad_row(bool beside, bool reached)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var release = new IOException("injected release failure");
            using var engine = new SharedEngine(Sharing(file, false));
            using var other = beside ? engine.Query("large", new Query { ForUpdate = true }) : null;
            var releases = 0;
            engine.OwnershipStage = stage => { if (stage == "ended-transaction-thread" && releases++ == 0) throw release; };

            var reader = engine.Query("rows", BadRow());

            engine.OwnershipStage = null;
            releases.Should().BeGreaterThan(0);
            reader.Read().Should().BeTrue();
            reader.Read().Should().BeTrue();
            if (reached) Attached(Record.Exception(() => reader.Read()), release, ReleaseKey);
            // The error that carries it is history, but it was reported.
            if (reached) engine.Query("rows", new Query()).Dispose();
            // A caller that stops before the bad row hears of the failed end here.
            Record.Exception(() => reader.Dispose()).Should().BeSameAs(reached ? null : release);
            Record.Exception(() => reader.Dispose()).Should().BeNull();
        }

        /// <summary>A statement of a transaction handle fails, and then the end of a result of its connection.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Failed_end_of_a_result_does_not_hide_why_a_transaction_handle_failed(bool wentOn)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var release = new LiteException(0, "injected open failure of the cleanup");
            using var engine = new SharedEngine(Sharing(file, false));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            Exception inner = null;

            var failure = Record.Exception(() =>
            {
                using var outer = engine.Query("large", new Query());
                outer.Read().Should().BeTrue();
                db.GetCollection("rows").Insert(Row(20));
                using (var transaction = db.BeginTransaction())
                {
                    inner = Record.Exception(() => transaction.GetCollection("rows").Insert(Row(1)));
                    if (!wentOn) engine.SimulateOpenEngine = () => throw release;
                    if (!wentOn) throw inner;
                }
                using (var transaction = db.BeginTransaction())
                {
                    transaction.GetCollection("rows").Insert(Row(21));
                    transaction.Commit();
                }
                engine.SimulateOpenEngine = () => throw release;
            });
            engine.SimulateOpenEngine = null;

            inner.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
            failure.Should().BeSameAs(wentOn ? release : inner);
            if (!wentOn) Attached(failure, release, ReleaseKey);
        }

        /// <summary>The input of a statement loops over a result, and a statement in that loop fails.</summary>
        [Theory]
        [SharedLayouts]
        public void Failed_end_of_a_result_does_not_hide_why_a_nested_call_failed(bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var release = new IOException("injected release failure");
            using var engine = new SharedEngine(Sharing(file, oneFile));
            Exception inner = null;
            IEnumerable<BsonDocument> Input()
            {
                using (var reader = engine.Query("large", new Query { ForUpdate = true }))
                {
                    reader.Read().Should().BeTrue();
                    engine.OwnershipStage = stage => { if (stage == "result-reconciled") throw release; };
                    inner = Record.Exception(() => engine.Update("rows", new[] { Unique(1, 2) }));
                    if (inner != null) throw inner;
                }
                yield break;
            }

            var failure = Record.Exception(() => engine.Insert("other", Input(), BsonAutoId.Int32));
            engine.OwnershipStage = null;

            inner.Should().NotBeNull();
            failure.Should().BeSameAs(inner);
            Attached(failure, release, ReleaseKey);
        }

        /// <summary>The same for a result that streams from a snapshot of its own, or from the cached one.</summary>
        [Theory]
        [SharedLayouts("row", false)]
        [SharedLayouts("call", false)]
        [SharedLayouts("call", true)]
        [SharedLayouts("read-on", false)]
        public void Failed_end_of_a_snapshot_result_does_not_hide_the_first_error(string by, bool cached, bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var release = new IOException("injected release failure");
            var settings = Sharing(file, oneFile);
            if (by != "call") settings.ReadTransform = (collection, value) =>
                collection == "large" && value["_id"] == 200 ? throw new FormatException("the transform failed") : value;
            using var engine = new SharedEngine(settings);
            Exception inner = null;

            var failure = Record.Exception(() =>
            {
                for (var warm = 0; cached && warm < 3; warm++) engine.Query("rows", new Query()).Dispose();
                using var reader = engine.Query("large", new Query());
                reader.Read().Should().BeTrue();
                Field(reader, "_retains").Should().BeNull("it does not keep the database");
                FailEnd(reader, release);
                inner = Record.Exception(() =>
                {
                    if (by == "call") engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
                    else while (reader.Read()) { }
                });
                if (by != "read-on") throw inner;
                reader.Read().Should().BeFalse("a failed transform ends the query, and the caller sees that it ended");
            });

            inner.Should().NotBeNull();
            failure.Should().BeSameAs(by == "read-on" ? release : inner);
            if (by != "read-on") Attached(failure, release, ReleaseKey);
        }

        /// <summary>A success of another thread says nothing about the error on its way here.</summary>
        [Fact]
        public void Success_of_another_thread_does_not_clear_the_error_of_a_call()
        {
            using var file = new Database(null);
            file.Seed();
            Fill(file);
            var release = new IOException("injected release failure");
            using var engine = new SharedEngine(Sharing(file, false));
            Exception inner = null;

            var failure = Record.Exception(() =>
            {
                using var reader = engine.Query("large", new Query { ForUpdate = true });
                reader.Read().Should().BeTrue();
                inner = Record.Exception(() => engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32));
                OnAnotherThread(() => engine.Commit());
                engine.OwnershipStage = stage => { if (stage == "result-reconciled") throw release; };
                if (inner != null) throw inner;
            });
            engine.OwnershipStage = null;

            inner.Should().NotBeNull();
            failure.Should().BeSameAs(inner);
            Attached(failure, release, ReleaseKey);
        }

        /// <summary>The close of the engine fails, and then the rest of the Dispose.</summary>
        [Theory]
        [SharedLayouts]
        public void Dispose_reports_its_first_error(bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            var first = new IOException("injected close failure");
            var second = new IOException("injected later failure");
            var engine = new SharedEngine(Sharing(file, oneFile));
            engine.BeginTrans().Should().BeTrue();
            engine.Insert("rows", new[] { Row(20) }, BsonAutoId.Int32);
            var stages = new List<string>();
            engine.OwnershipStage = stage =>
            {
                if (stage == "dispose-waits-for-pin") return; // the disposing thread, which the holder can overtake
                stages.Add(stage);
                if (stage == "core-closed") throw first;
                if (stages.Contains("core-closed") && stage != "core-closed") throw second;
            };

            var failure = Record.Exception(() => engine.Dispose());
            engine.OwnershipStage = null;

            failure.Should().BeSameAs(first, string.Join(", ", stages));
            stages.IndexOf("core-closed").Should().BeLessThan(stages.Count - 1, "another step failed");
            Attached(failure, second, ReleaseKey);
            file.Verify();
        }
    }
}
