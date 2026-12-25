#if !NETFRAMEWORK
#pragma warning disable LITEDB_EXPERIMENTAL_COORDINATOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Coordinated;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>What a client's document source does or throws concerns its own operation, not the coordinator's engine.</summary>
    [Collection(CoordinatorPlatform_Tests.Collection)]
    public class CoordinatorNestedCalls_Tests
    {
        private sealed class Pair : IDisposable
        {
            private readonly TempFile _file = new TempFile();
            private readonly CoordinatedEngine _host;
            public CoordinatedEngine HostEngine => _host;
            public readonly CoordinatedEngine ClientEngine;
            public readonly LiteDatabase Host;
            public readonly LiteDatabase Client;

            public Pair()
            {
                _host = new CoordinatedEngine(_file.Filename);
                ClientEngine = new CoordinatedEngine(_file.Filename);
                Host = new LiteDatabase(_host, disposeOnClose: false);
                Client = new LiteDatabase(ClientEngine, disposeOnClose: false);
                ClientEngine.IsCoordinator.Should().BeFalse();
            }

            public void Dispose()
            {
                Client.Dispose();
                Host.Dispose();
                ClientEngine.Dispose();
                _host.Dispose();
                _file.Dispose();
            }
        }

        private static BsonDocument Doc(int id) => new BsonDocument { ["_id"] = id };

        private static int[] Ids(ILiteDatabase db, string collection) =>
            db.GetCollection(collection).FindAll().Select(x => x["_id"].AsInt32).ToArray();

        [Theory]
        [InlineData("insert")]
        [InlineData("upsert")]
        [InlineData("update")]
        public void A_client_that_disconnects_during_a_write_does_not_stop_the_coordinator(string operation)
        {
            using var pair = new Pair();
            pair.Host.GetCollection("docs").Insert(new[] { Doc(1), Doc(2) });
            IEnumerable<BsonDocument> source()
            {
                yield return new BsonDocument { ["_id"] = operation == "insert" ? 10 : 1, ["changed"] = true };
                pair.ClientEngine.Dispose();
                yield return Doc(2);
            }
            var docs = pair.Client.GetCollection("docs");
            Action write = () => _ = operation == "insert" ? docs.Insert(source()) : operation == "upsert" ? docs.Upsert(source()) : docs.Update(source());

            write.Should().Throw<Exception>();

            // The write waits for the lock of the interrupted operation, which must have been rolled back.
            pair.Host.GetCollection("docs").Insert(Doc(3));
            Ids(pair.Host, "docs").Should().Equal(1, 2, 3);
            pair.Host.GetCollection("docs").Count("changed = true").Should().Be(0);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_io_error_of_the_clients_source_reaches_the_caller(bool transaction)
        {
            using var pair = new Pair();
            IEnumerable<BsonDocument> source()
            {
                yield return Doc(1);
                throw new FileNotFoundException("caller's file");
            }
            if (transaction) pair.Client.BeginTrans().Should().BeTrue();
            Action insert = () => pair.Client.GetCollection("docs").Insert(source());

            insert.Should().Throw<FileNotFoundException>().WithMessage("caller's file");
            if (transaction) pair.Client.Rollback().Should().BeFalse();

            pair.Client.GetCollection("docs").Insert(Doc(2));
            Ids(pair.Host, "docs").Should().Equal(2);
            Ids(pair.Client, "docs").Should().Equal(2);
        }

        [Fact]
        public void A_source_can_use_the_database_inside_its_operation()
        {
            using var pair = new Pair();
            var docs = pair.Client.GetCollection("docs");
            docs.Insert(Doc(1));
            IEnumerable<BsonDocument> source(bool fail)
            {
                yield return Doc(2);
                Ids(pair.Client, "docs").Should().Equal(1, 2);
                IEnumerable<BsonDocument> inner()
                {
                    yield return Doc(5);
                    pair.Client.GetCollection("log").Insert(Doc(6));
                }
                pair.Client.GetCollection("log").Insert(inner()).Should().Be(1);
                yield return Doc(3);
                if (fail) throw new InvalidOperationException("source");
            }

            Action failing = () => docs.Insert(source(true));
            failing.Should().Throw<InvalidOperationException>();
            Ids(pair.Host, "docs").Should().Equal(1);
            pair.Host.CollectionExists("log").Should().BeFalse("the nested writes belong to the operation");

            docs.Insert(source(false)).Should().Be(2);
            Ids(pair.Host, "docs").Should().Equal(1, 2, 3);
            Ids(pair.Client, "log").Should().Equal(5, 6);
        }

        [Fact]
        public void An_error_of_a_nested_call_reaches_the_source()
        {
            using var pair = new Pair();
            var docs = pair.Client.GetCollection("docs");
            docs.Insert(Doc(1));
            IEnumerable<BsonDocument> source()
            {
                yield return Doc(2);
                pair.Client.GetCollection("docs").Insert(Doc(1));
            }

            Action insert = () => docs.Insert(source());

            insert.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
            docs.Insert(Doc(3));
            Ids(pair.Host, "docs").Should().Equal(1, 3);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void File_storage_works_on_a_client(bool transaction)
        {
            using var pair = new Pair();
            var old = Enumerable.Range(0, 600_000).Select(x => (byte)x).ToArray();
            var next = Enumerable.Reverse(old).ToArray();
            var files = pair.Client.FileStorage;
            void run(Action action)
            {
                if (transaction) pair.Client.BeginTrans().Should().BeTrue();
                action();
                if (transaction) pair.Client.Commit().Should().BeTrue();
            }
            byte[] content()
            {
                var read = new MemoryStream();
                pair.Host.FileStorage.Download("file", read);
                return read.ToArray();
            }

            run(() => files.Upload("file", "old.bin", new MemoryStream(old)));
            content().Should().Equal(old);
            run(() => { using (var writer = files.OpenWrite("file", "new.bin")) writer.Write(next, 0, next.Length); });
            content().Should().Equal(next);
            run(() => files.SetMetadata("file", new BsonDocument { ["a"] = 1 }).Should().BeTrue());
            pair.Host.FileStorage.FindById("file").Metadata["a"].AsInt32.Should().Be(1);
            run(() => files.Delete("file").Should().BeTrue());
            pair.Host.FileStorage.Exists("file").Should().BeFalse();
            pair.Host.GetCollection("_chunks").Count().Should().Be(0);
        }

        private sealed class Source : IEnumerable<BsonDocument>, IEnumerator<BsonDocument>
        {
            private readonly string _failAt;
            private readonly Exception _error;
            private int _next = 10;

            internal Source(string failAt, Exception error) => (_failAt, _error) = (failAt, error);

            private Source At(string step) => step == _failAt ? throw _error : this;

            public IEnumerator<BsonDocument> GetEnumerator() => this.At("open");
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this.GetEnumerator();
            public BsonDocument Current => Doc(this.At("current")._next);
            object System.Collections.IEnumerator.Current => this.Current;
            public bool MoveNext() => ++this.At("move")._next < 13;
            public void Reset() => throw new NotSupportedException();
            
            internal int Disposed;

            public void Dispose()
            {
                Disposed++;
                this.At("dispose");
            }
        }

        [Theory]
        [InlineData("open")]
        [InlineData("move")]
        [InlineData("current")]
        [InlineData("dispose")]
        public void An_error_of_the_source_reaches_the_caller_and_the_session_goes_on(string failAt)
        {
            using var pair = new Pair();
            var docs = pair.Client.GetCollection("docs");
            // The message cannot be sent as UTF-8.
            var error = new IOException("\ud800");
            // The engine itself: a collection disposes the source inside an iterator of its own.
            Action insert = () => pair.ClientEngine.Insert("docs", new Source(failAt, error), BsonAutoId.Int32);

            insert.Should().Throw<IOException>().Which.Should().BeSameAs(error);
            docs.Insert(Doc(1));
            Ids(pair.Host, "docs").Should().Equal(1);
            docs.Insert(new Source("", error)).Should().Be(2);
        }

        [Fact]
        public void A_missing_source_is_refused_before_the_operation_starts()
        {
            using var pair = new Pair();
            Action insert = () => pair.ClientEngine.Insert("docs", null, BsonAutoId.ObjectId);
            insert.Should().Throw<ArgumentNullException>();
            pair.Client.GetCollection("docs").Insert(Doc(1));
            Ids(pair.Host, "docs").Should().Equal(1);
        }

        [Theory]
        [InlineData("insert")]
        [InlineData("upsert")]
        [InlineData("deleteMany")]
        [InlineData("begin")]
        [InlineData("query")]
        public void A_nested_call_is_refused_once_the_coordinator_is_lost(string nested)
        {
            using var pair = new Pair();
            var docs = pair.Client.GetCollection("docs");
            var log = pair.Client.GetCollection("log");
            docs.Insert(Doc(1));
            log.Insert(Doc(1));
            var refused = 0;
            IEnumerable<BsonDocument> source()
            {
                yield return Doc(2);
                pair.HostEngine.CrashCoordinator();
                for (var i = 0; i < 2; i++)
                {
                    Action call = () => _ = nested == "insert" ? log.Insert(Doc(5)).AsInt32 : nested == "upsert" ? log.Upsert(new[] { Doc(5) }) :
                        nested == "deleteMany" ? log.DeleteMany("_id > 0") : nested == "begin" ? (pair.Client.BeginTrans() ? 1 : 0) : log.FindAll().Count();
                    call.Should().Throw<LiteException>();
                    refused++;
                }
            }
            Action insert = () => docs.Insert(source());

            insert.Should().Throw<LiteException>();
            refused.Should().Be(2);
            Ids(pair.Client, "docs").Should().Equal(1);
            Ids(pair.Client, "log").Should().Equal(1);
            docs.Insert(Doc(3));
            Ids(pair.Client, "docs").Should().Equal(1, 3);
        }

        [Fact]
        public void A_source_reads_a_snapshot_until_its_operation_has_written()
        {
            using var pair = new Pair();
            var docs = pair.Client.GetCollection("docs");
            pair.Host.GetCollection("from").Insert(Enumerable.Range(1, 5).Select(Doc));
            pair.ClientEngine.Query("from", new Query()).Dispose();
            var ipc = pair.ClientEngine.IpcReads;
            var before = -1L;
            IEnumerable<BsonDocument> source()
            {
                foreach (var doc in pair.Client.GetCollection("from").FindAll())
                {
                    if (before < 0) before = pair.ClientEngine.IpcReads;
                    yield return doc;
                }
                Ids(pair.Client, "docs").Should().Equal(1, 2, 3, 4, 5);
            }

            docs.Insert(source()).Should().Be(5);

            before.Should().Be(ipc, "nothing is written yet, so the copy streams from a snapshot");
            pair.ClientEngine.IpcReads.Should().BeGreaterThan(ipc);
            Ids(pair.Client, "docs").Should().Equal(1, 2, 3, 4, 5);
        }

        [Fact]
        public void A_source_that_completes_the_transaction_gets_an_error()
        {
            using var pair = new Pair();
            var docs = pair.Client.GetCollection("docs");
            IEnumerable<BsonDocument> source()
            {
                yield return Doc(2);
                try { pair.Client.GetCollection("docs").Insert(Doc(2)); }
                catch (LiteException) { }
            }
            Action insert = () => docs.Insert(source());
            insert.Should().Throw<LiteException>().WithMessage("*was not stored*");
            docs.Insert(Doc(1));
            Ids(pair.Host, "docs").Should().Equal(1);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_source_cannot_write_after_its_operation_failed(bool lost)
        {
            using var pair = new Pair();
            var docs = pair.Client.GetCollection("docs");
            docs.Insert(Doc(1));
            Exception late = null;
            IEnumerable<BsonDocument> source()
            {
                try
                {
                    yield return Doc(2);
                    if (lost) pair.HostEngine.CrashCoordinator();
                    yield return Doc(1);
                    yield return Doc(3);
                }
                finally
                {
                    late = Record.Exception(() => pair.Client.GetCollection("log").Insert(Doc(7)));
                }
            }
            var time = System.Diagnostics.Stopwatch.StartNew();
            Action insert = () => pair.ClientEngine.Insert("docs", source(), BsonAutoId.Int32);
            insert.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(lost ? 0 : LiteException.INDEX_DUPLICATE_KEY);
            time.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4), "nothing waits for a coordinator that is gone");
            late.Should().BeOfType<LiteException>();
            pair.Client.CollectionExists("log").Should().BeFalse();
            docs.Insert(Doc(4));
            Ids(pair.Client, "docs").Should().Equal(1, 4);
        }

        [Fact]
        public void The_next_write_works_after_a_source_failed_beside_a_lost_coordinator()
        {
            using var pair = new Pair();
            var docs = pair.Client.GetCollection("docs");
            docs.Insert(Doc(1));
            var error = new IOException("mine");
            IEnumerable<BsonDocument> source()
            {
                yield return Doc(2);
                pair.HostEngine.CrashCoordinator();
                throw error;
            }
            Action insert = () => docs.Insert(source());
            insert.Should().Throw<IOException>().Which.Should().BeSameAs(error);
            docs.Insert(Doc(3));
            Ids(pair.Client, "docs").Should().Equal(1, 3);
        }

        [Fact]
        public void A_nested_call_that_cannot_be_sent_does_not_end_the_operation()
        {
            using var pair = new Pair();
            IEnumerable<BsonDocument> source()
            {
                yield return Doc(1);
                Record.Exception(() => pair.ClientEngine.Insert("\ud800", new[] { Doc(1) }, BsonAutoId.Int32)).Should().NotBeNull();
                yield return Doc(2);
            }
            pair.Client.GetCollection("docs").Insert(source()).Should().Be(2);
            Ids(pair.Host, "docs").Should().Equal(1, 2);
        }

        [Fact]
        public void A_file_is_not_replaced_outside_its_lost_transaction()
        {
            using var pair = new Pair();
            pair.Client.FileStorage.Upload("file", "old.bin", new MemoryStream(new byte[] { 1 }));
            pair.Client.BeginTrans().Should().BeTrue();
            var writer = pair.Client.FileStorage.OpenWrite("file", "new.bin");
            writer.Write(new byte[10], 0, 10);
            pair.HostEngine.CrashCoordinator();
            Action dispose = () => writer.Dispose();
            dispose.Should().Throw<LiteException>();
            pair.Client.FileStorage.FindById("file").Length.Should().Be(1);
        }

        [Fact]
        public void A_source_sees_its_own_deletion_and_later_reads_use_the_snapshot_again()
        {
            using var pair = new Pair();
            var docs = pair.Client.GetCollection("docs");
            docs.Insert(new[] { Doc(1), Doc(2) });
            IEnumerable<BsonDocument> source()
            {
                docs.Delete(1).Should().BeTrue();
                Ids(pair.Client, "docs").Should().Equal(2);
                yield return Doc(3);
            }
            docs.Insert(source());
            var ipc = pair.ClientEngine.IpcReads;
            Ids(pair.Client, "docs").Should().Equal(2, 3);
            pair.ClientEngine.IpcReads.Should().Be(ipc);
        }

        [Fact]
        public void A_refused_operation_disposes_its_source_and_reports_its_own_error()
        {
            using var pair = new Pair();
            pair.ClientEngine.Insert("docs", new[] { Doc(11) }, BsonAutoId.Int32);
            var source = new Source("dispose", new IOException("dispose"));
            Action insert = () => pair.ClientEngine.Insert("docs", source, BsonAutoId.Int32);
            insert.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
            source.Disposed.Should().Be(1);
        }

        [Fact]
        public void A_source_sees_what_its_select_into_wrote()
        {
            using var pair = new Pair();
            pair.Client.GetCollection("from").Insert(Enumerable.Range(1, 5).Select(Doc));
            var seen = 0;
            IEnumerable<BsonDocument> source()
            {
                pair.Client.Execute("SELECT $ INTO copied FROM from").Dispose();
                seen = pair.Client.GetCollection("copied").Count();
                yield return Doc(1);
            }
            pair.Client.GetCollection("docs").Insert(source());
            seen.Should().Be(5);
        }

        [Fact]
        public void A_vector_query_in_a_source_reads_committed_documents()
        {
            using var pair = new Pair();
            BsonDocument vector(int id) => new BsonDocument { ["_id"] = id, ["v"] = new BsonVector(new float[] { id, 1 }) };
            var docs = pair.Client.GetCollection("docs");
            docs.Insert(new[] { vector(1), vector(2) });
            var found = 0;
            IEnumerable<BsonDocument> source()
            {
                yield return vector(3);
                found = docs.Query().TopKNear(BsonExpression.Create("$.v"), new float[] { 1, 1 }, 10).ToArray().Length;
            }
            docs.Insert(source());
            found.Should().Be(2);
        }

        [Fact]
        public void A_refused_commit_leaves_the_transaction_of_a_client_as_it_was()
        {
            using var pair = new Pair();
            var docs = pair.Client.GetCollection("docs");
            docs.Insert(Doc(1));
            pair.Client.BeginTrans();
            IEnumerable<BsonDocument> source()
            {
                yield return Doc(2);
                Record.Exception(() => pair.Client.Commit()).Should().BeOfType<LiteException>();
            }
            docs.Insert(source());
            Ids(pair.Client, "docs").Should().Equal(1, 2);
            pair.Client.Commit().Should().BeTrue();
            Ids(pair.Host, "docs").Should().Equal(1, 2);
        }

        [Fact]
        public void A_client_replaces_a_file_without_the_read_transform_of_the_coordinator()
        {
            using var file = new TempFile();
            var transform = true;
            var settings = new EngineSettings
            {
                Filename = file.Filename,
                ReadTransform = (collection, value) =>
                {
                    if (!transform || collection != "_chunks" || !(value is BsonDocument document) || !document.ContainsKey("data")) return value;
                    return new BsonDocument { ["_id"] = document["_id"], ["data"] = new byte[document["data"].AsBinary.Length] };
                }
            };
            using var host = new CoordinatedEngine(settings);
            using var client = new CoordinatedEngine(file.Filename);
            client.IsCoordinator.Should().BeFalse();
            using var db = new LiteDatabase(client, disposeOnClose: false);
            var content = Enumerable.Repeat((byte)7, LiteFileStream<string>.MAX_CHUNK_SIZE + 5).ToArray();
            db.FileStorage.Upload("file", "old.bin", new MemoryStream(new byte[3]));
            using (var writer = db.FileStorage.OpenWrite("file", "new.bin")) writer.Write(content, 0, content.Length);
            transform = false;
            var read = new MemoryStream();
            db.FileStorage.Download("file", read);
            read.ToArray().Should().Equal(content);
        }

        [Fact]
        public void Sources_nested_too_deep_are_refused_by_the_coordinator()
        {
            using var pair = new Pair();
            var docs = pair.Client.GetCollection("docs");
            IEnumerable<BsonDocument> source(int depth)
            {
                yield return Doc(depth);
                if (depth < 100_000) docs.Insert(source(depth + 1));
            }
            Exception error = null;
            var thread = new System.Threading.Thread(() => error = Record.Exception(() => docs.Insert(source(1))), 1 << 30);
            thread.Start();
            thread.Join();
            error.Should().BeOfType<LiteException>();
            pair.Host.GetCollection("docs").Count().Should().Be(0);
            docs.Insert(Doc(1));
        }
    }
}
#endif
