using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

                engine.SimulateDiskWriteFail = _ => throw error;
                Action write = () => docs.Insert(Doc(2));
                write.Should().Throw<IOException>();
                engine.SimulateDiskWriteFail = null;
                Action read = () => docs.Count();
                read.Should().Throw<IOException>().WithMessage("*Engine closed*");
            }
            using var reopened = new LiteDatabase(file.Filename);
            Ids(reopened, "docs").Should().Contain(1);
        }

        [Theory]
        [InlineData("failure", false)]
        [InlineData("failure", true)]
        [InlineData("commit", false)]
        [InlineData("commit", true)]
        [InlineData("rollback", false)]
        [InlineData("rollback", true)]
        public void A_source_that_ends_the_transaction_gets_an_error_and_the_engine_goes_on(string nested, bool transaction)
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename))
            {
                var docs = db.GetCollection("docs");
                docs.Insert(Doc(1));
                IEnumerable<BsonDocument> source()
                {
                    yield return Doc(2);
                    if (nested == "commit") db.Commit();
                    else if (nested == "rollback") db.Rollback();
                    else
                    {
                        try { db.GetCollection("docs").Insert(Doc(1)); }
                        catch (LiteException) { }
                    }
                }
                if (transaction) db.BeginTrans();
                Action insert = () => docs.Insert(source());

                insert.Should().Throw<LiteException>().WithMessage("*was not stored*");
                if (transaction) db.Rollback();
                Ids(db, "docs").Should().Equal(nested == "commit" ? new[] { 1, 2 } : new[] { 1 }, "nothing but a commit stores the first document");
                docs.Insert(Doc(3));
                db.BeginTrans().Should().BeTrue();
                docs.Insert(Doc(4));
                db.Commit().Should().BeTrue();
                db.Checkpoint();
            }
            using var reopened = new LiteDatabase(file.Filename);
            Ids(reopened, "docs").Should().Equal(nested == "commit" ? new[] { 1, 2, 3, 4 } : new[] { 1, 3, 4 });
        }

        private sealed class DisposeFails : IEnumerable<BsonDocument>, IEnumerator<BsonDocument>
        {
            private int _id;
            internal int Disposed;

            public IEnumerator<BsonDocument> GetEnumerator() => this;
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this;
            public BsonDocument Current => Doc(_id);
            object System.Collections.IEnumerator.Current => this.Current;
            public bool MoveNext() => ++_id < 3;
            public void Reset() => throw new NotSupportedException();

            public void Dispose()
            {
                Disposed++;
                throw new IOException("dispose");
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
