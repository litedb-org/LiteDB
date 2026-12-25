using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A document source that uses the database itself, swallows what happens there, or throws the same
    /// exception object more than once.
    /// </summary>
    public class CallerSourceNesting_Tests
    {
        private static BsonDocument Doc(int id) => new BsonDocument { ["_id"] = id, ["pad"] = new byte[3000] };

        private static int[] Ids(ILiteDatabase db, string collection) =>
            db.GetCollection(collection).FindAll().Select(x => x["_id"].AsInt32).ToArray();

        private static IEnumerable<BsonDocument> Throwing(Exception error)
        {
            yield return Doc(50);
            throw error;
        }

        [Theory]
        [InlineData("source")]
        [InlineData("nested source")]
        [InlineData("transform")]
        public void An_error_the_caller_threw_once_still_stops_the_engine_when_storage_throws_it(string first)
        {
            var error = new IOException("shared");
            var transform = false;
            using var file = new TempFile();
            using (var engine = new LiteEngine(new EngineSettings
            {
                Filename = file.Filename,
                ReadTransform = (collection, value) => transform ? throw error : value
            }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var docs = db.GetCollection("docs");
                docs.Insert(Doc(1));
                IEnumerable<BsonDocument> nested()
                {
                    yield return Doc(40);
                    db.GetCollection("other").Insert(Throwing(error));
                }
                transform = first == "transform";
                Action run = () => _ = first == "transform" ? docs.FindAll().Count() : docs.Insert(first == "source" ? Throwing(error) : nested());
                run.Should().Throw<IOException>().Which.Should().BeSameAs(error);
                transform = false;
                Ids(db, "docs").Should().Equal(1);

                // A read: a failed write stops the engine by another way as well.
                engine.SimulateDiskReadFail = _ => throw error;
                Action update = () => docs.Update(Doc(1));
                update.Should().Throw<IOException>();
                engine.SimulateDiskReadFail = null;
                Action read = () => docs.Count();
                read.Should().Throw<IOException>().WithMessage("*Engine closed*");
            }
            using var reopened = new LiteDatabase(file.Filename);
            Ids(reopened, "docs").Should().Contain(1);
        }

        public static IEnumerable<object[]> Ends() =>
            from operation in new[] { "insert", "upsert", "update", "delete" }
            from nested in new[] { "failure", "commit", "rollback" }
            from transaction in new[] { false, true }
            from last in new[] { false, true }
            select new object[] { operation, nested, transaction, last };

        [Theory]
        [MemberData(nameof(Ends))]
        public void A_source_that_ends_the_transaction_gets_an_error_and_the_engine_goes_on(string operation, string nested, bool transaction, bool last)
        {
            using var file = new TempFile();
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var docs = db.GetCollection("docs");
                docs.Insert(Doc(1));
                IEnumerable<int> source()
                {
                    yield return operation == "insert" ? 2 : 1;
                    if (nested == "commit") db.Commit();
                    else if (nested == "rollback") db.Rollback();
                    else
                    {
                        try { db.GetCollection("docs").Insert(new[] { Doc(1), Doc(1) }); }
                        catch (LiteException) { }
                    }
                    if (!last) yield return operation == "insert" ? 5 : 1;
                }
                if (transaction) db.BeginTrans();
                Action run = () => _ = operation == "insert" ? engine.Insert("docs", source().Select(Doc), BsonAutoId.Int32) :
                    operation == "upsert" ? engine.Upsert("docs", source().Select(Doc), BsonAutoId.Int32) :
                    operation == "update" ? engine.Update("docs", source().Select(Doc)) : engine.Delete("docs", source().Select(x => (BsonValue)x));

                run.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(0);
                if (transaction) db.Rollback();
                Ids(db, "docs").Should().Equal(new[] { 1 }, "the operation failed as a whole");
                docs.Insert(Doc(3));
                db.BeginTrans().Should().BeTrue();
                docs.Insert(Doc(4));
                db.Commit().Should().BeTrue();
                db.Checkpoint();
            }
            using var reopened = new LiteDatabase(file.Filename);
            Ids(reopened, "docs").Should().Equal(1, 3, 4);
        }

        [Fact]
        public void A_source_cannot_commit_a_document_that_was_refused()
        {
            using var db = new LiteDatabase(":memory:");
            var docs = db.GetCollection("docs");
            docs.EnsureIndex("k", true);
            docs.Insert(new BsonDocument { ["_id"] = 1, ["k"] = 1 });
            IEnumerable<BsonDocument> source()
            {
                try { yield return new BsonDocument { ["_id"] = 2, ["k"] = 1 }; }
                finally { db.Commit(); }
            }
            Action insert = () => docs.Insert(source());
            insert.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
            Ids(db, "docs").Should().Equal(1);
        }

        [Fact]
        public void A_source_that_hides_a_storage_failure_reports_the_stopped_engine()
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            engine.Insert("docs", new[] { Doc(1) }, BsonAutoId.Int32);
            IEnumerable<BsonDocument> source()
            {
                yield return Doc(2);
                engine.SimulateDiskReadFail = _ => throw new IOException("disk");
                try { engine.Update("docs", new[] { Doc(1) }); }
                catch (IOException) { }
            }
            Action insert = () => engine.Insert("other", source(), BsonAutoId.Int32);
            insert.Should().Throw<IOException>().WithMessage("*Engine closed*");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_error_of_the_caller_inside_a_nested_query_does_not_stop_the_engine(bool transform)
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(new EngineSettings
            {
                Filename = file.Filename,
                ReadTransform = (collection, value) => transform && collection == "docs" ? throw new IOException("transform") : value
            });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("docs").Insert(Doc(1));
            var inner = transform ? "SELECT $ FROM docs" : "SELECT $ FROM $file(\"" + file.Filename.Replace('\\', '/') + ".missing.json\")";
            Action query = () => db.Execute("SELECT $ FROM $query('" + inner + "')").ToList();
            query.Should().Throw<IOException>();
            transform = false;
            Ids(db, "docs").Should().Equal(1);
        }

        [Fact]
        public void Sources_of_several_threads_can_throw_the_same_exception()
        {
            using var db = new LiteDatabase(":memory:");
            var error = new IOException("cached");
            var other = 0;
            var threads = Enumerable.Range(1, 4).Select(thread => new Thread(() =>
            {
                for (var i = 0; i < 300; i++)
                {
                    try { db.GetCollection("docs" + thread).Insert(Throwing(error)); }
                    catch (IOException ex) when (ReferenceEquals(ex, error)) { }
                    catch (Exception) { Interlocked.Increment(ref other); }
                }
            }) { IsBackground = true }).ToArray();
            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join(TimeSpan.FromSeconds(60)).Should().BeTrue();
            other.Should().Be(0);
            db.GetCollection("docs").Insert(Doc(1));
        }

        private sealed class DisposeFails : IEnumerable<BsonDocument>, IEnumerator<BsonDocument>
        {
            private int _id;
            internal int Disposed;
            internal readonly IOException Error = new IOException("dispose");

            public IEnumerator<BsonDocument> GetEnumerator() => this;
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this;
            public BsonDocument Current => Doc(_id);
            object System.Collections.IEnumerator.Current => this.Current;
            public bool MoveNext() => ++_id < 3;
            public void Reset() => throw new NotSupportedException();

            public void Dispose()
            {
                Disposed++;
                throw Error;
            }
        }

        [Fact]
        public void An_error_while_the_source_is_disposed_does_not_replace_the_error_of_the_operation()
        {
            using var db = new LiteDatabase(":memory:");
            var docs = db.GetCollection("docs");
            docs.Insert(Doc(1));
            var source = new DisposeFails();
            Action insert = () => docs.Insert(source);

            insert.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
            source.Disposed.Should().Be(1);
            Ids(db, "docs").Should().Equal(1);
            docs.Insert(Doc(2));
        }

        [Fact]
        public void An_ignored_error_of_a_source_does_not_hide_a_later_storage_failure()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            engine.Insert("docs", new[] { Doc(1) }, BsonAutoId.Int32);
            var source = new DisposeFails();
            Action insert = () => engine.Insert("docs", source, BsonAutoId.Int32);
            insert.Should().Throw<LiteException>();
            engine.SimulateDiskReadFail = _ => throw source.Error;
            Action update = () => engine.Update("docs", new[] { Doc(1) });
            update.Should().Throw<IOException>();
            engine.SimulateDiskReadFail = null;
            update.Should().Throw<IOException>().WithMessage("*Engine closed*");
        }

        [Fact]
        public void A_storage_failure_is_not_hidden_by_a_source_that_fails_to_dispose()
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, TransactionPageLimit = 1 });
            engine.Insert("docs", new[] { Doc(100) }, BsonAutoId.Int32);
            engine.SimulateDiskWriteFail = _ => throw new IOException("disk");
            Action insert = () => engine.Insert("docs", new DisposeFails(), BsonAutoId.Int32);
            insert.Should().Throw<IOException>().WithMessage("*disk*");
            engine.SimulateDiskWriteFail = null;
            Action read = () => engine.Query("docs", new Query()).Dispose();
            read.Should().Throw<IOException>().WithMessage("*Engine closed*");
        }

        [Fact]
        public void A_failed_page_read_of_a_system_collection_stops_the_engine()
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename)) db.GetCollection("docs").Insert(Enumerable.Range(1, 50).Select(Doc));
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            engine.SimulateDiskReadFail = _ => throw new IOException("disk");
            Action dump = () =>
            {
                using var reader = engine.Query("$dump", new Query());
                while (reader.Read()) { }
            };
            dump.Should().Throw<IOException>().WithMessage("disk");
            Action read = () => engine.Query("docs", new Query()).Dispose();
            read.Should().Throw<IOException>().WithMessage("*Engine closed*", "only an external $file belongs to the caller");
        }
    }
}
