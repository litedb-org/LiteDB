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

                run.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(nested == "commit" ? LiteException.TRANSACTION_IN_USE : 0);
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

        private sealed class ThrowsTwice : IEnumerable<BsonDocument>, IEnumerator<BsonDocument>
        {
            internal Exception Error;
            public BsonDocument Current { get; private set; }
            object System.Collections.IEnumerator.Current => this.Current;
            public IEnumerator<BsonDocument> GetEnumerator() => this;
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this;
            public bool MoveNext()
            {
                if (this.Current != null) throw Error;
                this.Current = Doc(1);
                return true;
            }
            public void Reset() => throw new NotSupportedException();
            public void Dispose() => throw Error;
        }

        /// <summary>One exception object, thrown again by the Dispose of the source, is still an error of the caller.</summary>
        [Theory]
        [InlineData("insert", false)]
        [InlineData("upsert", false)]
        [InlineData("update", false)]
        [InlineData("insert", true)]
        public void An_error_that_the_source_throws_twice_does_not_stop_the_engine(string operation, bool damage)
        {
            using var file = new TempFile();
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename }))
            {
                engine.Insert("docs", new[] { Doc(1) }, BsonAutoId.Int32);
                // The second one says that a file is damaged, but another one
                Exception error = damage ? LiteException.InvalidDatafileState("another file") : new IOException("network");
                var source = new ThrowsTwice { Error = error };
                Action run = () => _ = operation == "insert" ? engine.Insert("other", source, BsonAutoId.Int32) :
                    operation == "upsert" ? engine.Upsert("docs", source, BsonAutoId.Int32) : engine.Update("docs", source);

                run.Should().Throw<Exception>().Which.Should().BeSameAs(error);
                engine.Insert("docs", new[] { Doc(3) }, BsonAutoId.Int32).Should().Be(1);
            }
            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0);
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

        /// <summary>
        /// An operation that failed ends its sources early and ignores their errors: that must not read pages, whose
        /// failure would have to stop the engine.
        /// </summary>
        [Theory]
        [InlineData("SELECT { k: @key, n: COUNT(*) } FROM docs GROUP BY k")]
        [InlineData("SELECT { k: @key, d: ARRAY(*) } FROM docs GROUP BY k HAVING COUNT(*) > 1")]
        [InlineData("SELECT { k: @key, d: FIRST(*) } FROM docs GROUP BY k ORDER BY k")]
        [InlineData("SELECT $ FROM docs ORDER BY k")]
        [InlineData("SELECT ITEMS(*) FROM docs")]
        public void Ending_a_nested_query_early_reads_no_page(string sql)
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename))
                db.GetCollection("docs").Insert(Enumerable.Range(1, 300).Select(i => new BsonDocument { ["_id"] = i, ["k"] = i % 3, ["pad"] = new string('x', 900) }));
            using var engine = new LiteEngine(file.Filename);
            var reads = 0;
            engine.SimulateDiskReadFail = _ => reads++;
            var reader = engine.Query("$query('" + sql.Replace("'", "\\'") + "')", new Query());
            reader.Read().Should().BeTrue();
            reads.Should().BeGreaterThan(0);
            reads = 0;
            reader.Dispose();
            reads.Should().Be(0);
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

        [Theory]
        [InlineData(ConnectionType.Direct, "source", true)]
        [InlineData(ConnectionType.Direct, "source", false)]
        [InlineData(ConnectionType.Direct, "query", true)]
        [InlineData(ConnectionType.Shared, "source", true)]
        [InlineData(ConnectionType.Shared, "source", false)]
        [InlineData(ConnectionType.Shared, "query", true)]
        [InlineData(ConnectionType.Shared, "query", false)]
        public void A_refused_commit_leaves_the_transaction_as_it_was(ConnectionType connection, string during, bool commit)
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Connection = connection });
            var docs = db.GetCollection("docs");
            docs.Insert(Enumerable.Range(1, 3).Select(Doc));
            db.BeginTrans();
            docs.Insert(Doc(10));
            void refused()
            {
                Action inner = () => db.Commit();
                inner.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.TRANSACTION_IN_USE);
            }
            IEnumerable<BsonDocument> source()
            {
                yield return Doc(11);
                refused();
                yield return Doc(12);
            }
            if (during == "source") docs.Insert(source()).Should().Be(2);
            else foreach (var _ in docs.FindAll()) refused();
            docs.Insert(Doc(20));

            (commit ? db.Commit() : db.Rollback()).Should().BeTrue();

            var added = !commit ? new int[0] : during == "source" ? new[] { 10, 11, 12, 20 } : new[] { 10, 20 };
            Ids(db, "docs").Should().Equal(new[] { 1, 2, 3 }.Concat(added));
        }

        [Fact]
        public void A_shared_copy_of_a_collection_into_itself_ends()
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Connection = ConnectionType.Shared });
            var docs = db.GetCollection("docs");
            docs.Insert(Enumerable.Range(1, 50).Select(Doc));
            docs.Insert(docs.FindAll().Take(1000).Select(x => new BsonDocument { ["pad"] = x["pad"] })).Should().Be(50);
        }

        private sealed class FailingLog : MemoryStream
        {
            internal int FailAt = -1;

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (FailAt >= 0 && FailAt-- == 0) throw new TimeoutException("log");
                base.Write(buffer, offset, count);
            }
        }

        public static IEnumerable<object[]> LostPages() =>
            from operation in new[] { "insert", "update", "delete" }
            from failAt in Enumerable.Range(0, 8)
            select new object[] { operation, failAt };

        [Theory]
        [MemberData(nameof(LostPages))]
        public void A_write_that_lost_pages_in_a_query_of_its_source_is_never_committed(string operation, int failAt)
        {
            using var log = new FailingLog();
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = log, TransactionPageLimit = 20 });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var docs = db.GetCollection("docs");
            docs.EnsureIndex("x");
            BsonDocument doc(int id) => new BsonDocument { ["_id"] = id, ["x"] = 1, ["pad"] = new byte[3000] };
            docs.Insert(Enumerable.Range(1, 50).Select(doc));
            var failed = false;
            IEnumerable<int> source()
            {
                for (var i = 1; i <= 30; i++) yield return operation == "insert" ? 100 + i : i;
                log.FailAt = failAt;
                try { docs.FindAll().Count(); }
                catch (Exception) { failed = true; }
                log.FailAt = -1;
            }
            Action run = () => _ = operation == "insert" ? engine.Insert("docs", source().Select(doc), BsonAutoId.Int32) :
                operation == "update" ? engine.Update("docs", source().Select(doc)) : engine.Delete("docs", source().Select(x => (BsonValue)x));

            var error = Record.Exception(run);

            (error != null).Should().Be(failed);
            var count = error != null || operation == "update" ? 50 : operation == "insert" ? 80 : 20;
            db.Checkpoint();
            docs.FindAll().Count().Should().Be(count);
            docs.Count("x = 1").Should().Be(count);
        }

        [Fact]
        public void The_first_of_two_errors_of_a_source_is_reported_and_forgotten()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            engine.Insert("docs", new[] { Doc(1) }, BsonAutoId.Int32);
            var error = new IOException("first");
            Action insert = () => engine.Insert("docs", new FailsTwice(error), BsonAutoId.Int32);
            insert.Should().Throw<IOException>().Which.Should().BeSameAs(error);
            engine.SimulateDiskReadFail = _ => throw error;
            Action update = () => engine.Update("docs", new[] { Doc(1) });
            update.Should().Throw<IOException>();
            engine.SimulateDiskReadFail = null;
            update.Should().Throw<IOException>().WithMessage("*Engine closed*");
        }

        [Fact]
        public void An_operation_of_the_sources_dispose_can_fail_with_the_same_exception_object()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            var error = new IOException("shared");
            IEnumerable<BsonDocument> failing() => Enumerable.Range(1, 1).Select<int, BsonDocument>(_ => throw error);
            IEnumerable<int> cleaning()
            {
                try { yield return 1; }
                finally { Record.Exception(() => engine.Insert("log", failing(), BsonAutoId.Int32)).Should().BeSameAs(error); }
            }
            Action insert = () => engine.Insert("docs", cleaning().Select<int, BsonDocument>(_ => throw error), BsonAutoId.Int32);
            insert.Should().Throw<IOException>().Which.Should().BeSameAs(error);
            engine.Insert("docs", new[] { Doc(1) }, BsonAutoId.Int32).Should().Be(1);
        }

        [Fact]
        public void An_error_of_a_source_that_rebuilt_the_database_does_not_stop_it()
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            IEnumerable<BsonDocument> source()
            {
                yield return Doc(1);
                engine.Rollback();
                engine.Rebuild();
                throw new IOException("source");
            }
            Action insert = () => engine.Insert("docs", source(), BsonAutoId.Int32);
            insert.Should().Throw<IOException>().WithMessage("source");
            engine.Insert("docs", new[] { Doc(2) }, BsonAutoId.Int32).Should().Be(1);
        }

        private sealed class FailsTwice : IEnumerable<BsonDocument>, IEnumerator<BsonDocument>
        {
            private readonly Exception _error;
            internal FailsTwice(Exception error) => _error = error;
            public IEnumerator<BsonDocument> GetEnumerator() => this;
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this;
            public BsonDocument Current => null;
            object System.Collections.IEnumerator.Current => null;
            public bool MoveNext() => throw _error;
            public void Reset() => throw new NotSupportedException();
            public void Dispose() => throw new InvalidOperationException("dispose");
        }
    }
}
