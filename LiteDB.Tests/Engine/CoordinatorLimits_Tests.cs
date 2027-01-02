#if !NETFRAMEWORK
#pragma warning disable LITEDB_EXPERIMENTAL_COORDINATOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Coordinated;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// What a client of the coordinator cannot send, or not receive, fails as that one operation:
    /// client and host stay in step, and nobody waits.
    /// </summary>
    [Collection(CoordinatorPlatform_Tests.Collection)]
    public class CoordinatorLimits_Tests
    {
        // The message around a document counts too: one just below the limit does not fit (-8).
        [Theory]
        [InlineData(-8)]
        [InlineData(5)]
        [InlineData(60_000_000)]
        public void Too_large_document_of_a_client_does_not_stop_the_host(int excess)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var hostDb = new LiteDatabase(host, disposeOnClose: false);
            using var clientDb = new LiteDatabase(client, disposeOnClose: false);
            var document = new BsonDocument { ["_id"] = 1, ["b"] = Array.Empty<byte>() };
            document["b"] = new byte[Constants.MAX_DOCUMENT_SIZE - document.GetBytesCount(true) + excess];

            Action insert = () => clientDb.GetCollection("docs").Insert(document);
            insert.Should().Throw<LiteException>().WithMessage("Document size exceed*");

            hostDb.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
            clientDb.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 3 });
            hostDb.GetCollection("docs").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(2, 3);
        }

        [Fact]
        public void Too_large_requests_and_replies_keep_client_and_host_in_step()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var hostDb = new LiteDatabase(host, disposeOnClose: false);
            using var clientDb = new LiteDatabase(client, disposeOnClose: false);
            var docs = clientDb.GetCollection("docs");
            docs.Insert(new BsonDocument { ["_id"] = 1, ["b"] = new byte[9_000_000] });
            docs.Insert(new BsonDocument { ["_id"] = 2 });
            docs.Insert(new BsonDocument { ["_id"] = 3 });

            var value = new BsonDocument { ["value"] = new byte[20_000_000] };
            Action update = () => clientDb.Execute("UPDATE docs SET n = LENGTH(@value) WHERE _id = 2", value).ToList();
            update.Should().Throw<LiteException>().WithMessage("Document size exceed*");

            // A read in a transaction goes through the coordinator, and this row has twice the size of the document.
            clientDb.BeginTrans().Should().BeTrue();
            docs.Insert(new BsonDocument { ["_id"] = 4 });
            Action read = () => clientDb.Execute("SELECT { a: $, b: $ } FROM docs").ToList();
            read.Should().Throw<LiteException>().WithMessage("Document size exceed*");
            docs.FindById(3)["_id"].AsInt32.Should().Be(3, "no answer of the failed read is left over");
            docs.FindById(1)["b"].AsBinary.Length.Should().Be(9_000_000);
            clientDb.Commit().Should().BeTrue();

            hostDb.GetCollection("docs").Count().Should().Be(4);
        }

        public enum SourceError { LongText, TextThatCannotBeEncoded, File, Timeout, Disposed, Pipe }

        public static IEnumerable<object[]> SourceErrors() =>
            from error in Enum.GetValues(typeof(SourceError)).Cast<SourceError>()
            from step in Enum.GetValues(typeof(SourceStep)).Cast<SourceStep>()
            select new object[] { error, step };

        // Created in the test: a test name contains the text of its arguments.
        private static Exception Create(SourceError error) => error switch
        {
            SourceError.LongText => new InvalidOperationException(new string('x', 20_000_000)),
            // Half of a surrogate pair cannot be encoded.
            SourceError.TextThatCannotBeEncoded => new InvalidOperationException("x\uD800"),
            // The others look like a broken connection, but the connection is fine.
            SourceError.File => new FileNotFoundException("source"),
            SourceError.Timeout => new TimeoutException("source"),
            SourceError.Disposed => new ObjectDisposedException("source"),
            _ => new InvalidOperationException("my pipeline failed")
        };

        public enum SourceStep { GetEnumerator, FirstDocument, SecondDocument, Dispose }

        // The coordinator waits for the client's next message, so the client must always tell it to stop.
        [Theory]
        [MemberData(nameof(SourceErrors))]
        public void Failing_source_of_a_client_blocks_nobody_and_reports_its_own_error(SourceError kind, SourceStep step)
        {
            var expected = Create(kind);
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var hostDb = new LiteDatabase(host, disposeOnClose: false);
            using var clientDb = new LiteDatabase(client, disposeOnClose: false);
            clientDb.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });

            // The engine directly: a collection wraps the source in an enumerable of its own.
            var error = Record.Exception(() => client.Insert("docs", new FailingSource(step, expected), BsonAutoId.ObjectId));
            ReferenceEquals(error, expected).Should().BeTrue("the caller gets its own error");

            var write = System.Threading.Tasks.Task.Run(() => hostDb.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 }));
            write.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the failed write released the coordinator");
            clientDb.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 3 });
            hostDb.GetCollection("docs").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 2, 3);
        }

        [Fact]
        public void Failing_source_does_not_disturb_another_thread_of_the_client()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var clientDb = new LiteDatabase(client, disposeOnClose: false);
            clientDb.BeginTrans().Should().BeTrue();
            clientDb.GetCollection("mine").Insert(new BsonDocument { ["_id"] = 1 });

            var other = System.Threading.Tasks.Task.Run(() => Record.Exception(() =>
                client.Insert("other", new FailingSource(SourceStep.SecondDocument, new IOException("source")), BsonAutoId.ObjectId)));
            other.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            other.Result.Message.Should().Be("source");

            clientDb.Commit().Should().BeTrue();
            clientDb.GetCollection("mine").Count().Should().Be(1);
        }

        [Fact]
        public void Lost_coordinator_ends_the_transaction_even_if_the_source_fails_too()
        {
            using var file = new TempFile();
            using var first = new CoordinatedEngine(file.Filename);
            using var second = new CoordinatedEngine(file.Filename);
            using var db = new LiteDatabase(second, disposeOnClose: false);
            db.BeginTrans().Should().BeTrue();
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });

            IEnumerable<BsonDocument> Source()
            {
                try
                {
                    yield return new BsonDocument { ["_id"] = 2 };
                    first.CrashCoordinator();
                    yield return new BsonDocument { ["_id"] = 3 };
                }
                finally
                {
                    throw new InvalidOperationException("source");
                }
            }

            Action insert = () => second.Insert("docs", Source(), BsonAutoId.ObjectId);
            insert.Should().Throw<LiteException>().WithMessage("*explicit transaction was aborted*");

            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 4 });
            db.GetCollection("docs").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(4);
        }

        [Fact]
        public void Missing_source_of_a_client_blocks_nobody()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);

            client.BeginTrans().Should().BeTrue();
            client.Insert("docs", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.ObjectId);
            Action insert = () => client.Insert("docs", null, BsonAutoId.ObjectId);
            insert.Should().Throw<ArgumentNullException>();
            client.Commit().Should().BeTrue("a local engine keeps the transaction open too");

            var write = System.Threading.Tasks.Task.Run(() => host.Insert("docs", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.ObjectId));
            write.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the failed write released the coordinator");
        }

        [Theory]
        [InlineData("success")]
        [InlineData("source fails")]
        [InlineData("engine refuses")]
        [InlineData("coordinator lost")]
        public void Source_of_a_client_is_closed_exactly_once(string outcome)
        {
            using var file = new TempFile();
            using var first = new CoordinatedEngine(file.Filename);
            using var second = new CoordinatedEngine(file.Filename);
            second.BeginTrans().Should().BeTrue();

            IEnumerable<BsonDocument> Source()
            {
                yield return new BsonDocument { ["_id"] = 1 };
                if (outcome == "source fails") throw new InvalidOperationException("source");
                if (outcome == "coordinator lost") first.CrashCoordinator();
                yield return new BsonDocument { ["_id"] = outcome == "engine refuses" ? 1 : 2 };
            }

            var source = new CountingSource(Source());
            var error = Record.Exception(() => second.Insert("docs", source, BsonAutoId.ObjectId));

            (error == null).Should().Be(outcome == "success");
            source.Disposed.Should().Be(1);
        }

        // The statement never reached the coordinator, so it changed nothing there.
        [Theory]
        [InlineData("UPDATE docs SET v = @value WHERE _id = 1")]
        [InlineData("SELECT { v: @value } INTO copy FROM docs")]
        [InlineData("SELECT $ FROM docs WHERE v = @value")]
        public void Statement_that_cannot_be_sent_leaves_the_transaction_open(string sql)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var hostDb = new LiteDatabase(host, disposeOnClose: false);
            using var clientDb = new LiteDatabase(client, disposeOnClose: false);
            var docs = clientDb.GetCollection("docs");

            clientDb.BeginTrans().Should().BeTrue();
            docs.Insert(new BsonDocument { ["_id"] = 1 });
            foreach (var value in new BsonValue[] { new byte[20_000_000], new BsonVector(new float[ushort.MaxValue + 1]) })
            {
                Action statement = () => clientDb.Execute(sql, new BsonDocument { ["value"] = value }).ToList();
                statement.Should().Throw<LiteException>().WithMessage(value.IsBinary ? "Document size exceed*" : "Vector has*");
            }
            docs.Insert(new BsonDocument { ["_id"] = 2 });
            clientDb.Commit().Should().BeTrue();

            hostDb.GetCollection("docs").FindAll().Select(x => x.ToString()).Should().Equal("{\"_id\":1}", "{\"_id\":2}");
            hostDb.GetCollectionNames().Should().Equal("docs");
        }

        // The coordinator's message around the record must not be what refuses it, after the old content is gone.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void File_record_is_accepted_or_refused_before_the_old_content_is_deleted(bool remote)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var db = new LiteDatabase(remote ? client : host, disposeOnClose: false);
            db.FileStorage.Upload("file", "old.bin", new MemoryStream(new byte[] { 1 }));
            using (var stream = db.FileStorage.OpenWrite("file", "new.bin", new BsonDocument { ["b"] = Array.Empty<byte>() })) stream.WriteByte(2);
            var largest = Constants.MAX_DOCUMENT_SIZE - 64 - db.GetCollection("_files").FindById("file").GetBytesCount(true);

            Action refused = () => db.FileStorage.OpenWrite("file", "new.bin", new BsonDocument { ["b"] = new byte[largest + 1] });
            refused.Should().Throw<LiteException>().WithMessage("Document size exceed*");
            Content().Should().Equal(2);

            using (var stream = db.FileStorage.OpenWrite("file", "new.bin", new BsonDocument { ["b"] = new byte[largest] })) stream.WriteByte(3);
            Content().Should().Equal(3);

            byte[] Content()
            {
                var content = new MemoryStream();
                db.FileStorage.Download("file", content);
                return content.ToArray();
            }
        }

        [Fact]
        public void Message_of_exactly_the_largest_size_is_sent_and_one_more_byte_is_not()
        {
            var message = new BsonDocument { ["b"] = Array.Empty<byte>() };
            var size = Constants.MAX_DOCUMENT_SIZE - message.GetBytesCount(true);

            message["b"] = new byte[size];
            CoordinatorProtocol.Read(new MemoryStream(CoordinatorProtocol.Frame(message)))["b"].AsBinary.Length.Should().Be(size);

            message["b"] = new byte[size + 1];
            Action frame = () => CoordinatorProtocol.Frame(message);
            frame.Should().Throw<LiteException>().WithMessage("Document size exceed*");

            // A peer without this check may still send one: the reader does not try to decode it.
            var header = BitConverter.GetBytes(Constants.MAX_DOCUMENT_SIZE + 1);
            Action read = () => CoordinatorProtocol.Read(new MemoryStream(header));
            read.Should().Throw<IOException>().WithMessage("Invalid coordinator message length*");
        }

        [Fact]
        public void Chunks_of_tiny_and_of_huge_rows_fit_into_a_message()
        {
            var tiny = new BsonDocument();
            var chunks = CoordinatorProtocol.Chunk(new BsonArray(Enumerable.Repeat(tiny, 1_000_000)));
            chunks.Sum(x => x.Count).Should().Be(1_000_000);
            chunks.Should().OnlyContain(x => x.GetBytesCount(true) <= CoordinatorProtocol.MaxRowChunkBytes + 5);
            CoordinatorProtocol.MaxRowChunkBytes.Should().BeLessThan(CoordinatorProtocol.MaxMessageBytes - 1_024);

            // Counts as more than 2 GB, so its size must not wrap around when it is added to the first row.
            var vector = new BsonVector(new float[ushort.MaxValue]);
            var huge = new BsonArray(Enumerable.Repeat((BsonValue)vector, 8_193));
            CoordinatorProtocol.Chunk(new BsonArray { new string('x', 5_000), huge }).Should().HaveCount(2);
        }

        // The client refuses the vector while it encodes the message, the host when it checks the document.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Oversized_vector_of_client_or_host_blocks_nobody(bool transaction)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var hostDb = new LiteDatabase(host, disposeOnClose: false);
            using var clientDb = new LiteDatabase(client, disposeOnClose: false);
            var clientDocs = clientDb.GetCollection("docs");
            var hostDocs = hostDb.GetCollection("docs");
            hostDocs.Insert(new BsonDocument { ["_id"] = 1 });

            foreach (var db in new[] { clientDb, hostDb })
            {
                if (transaction) db.BeginTrans();
                Action insert = () => db.GetCollection("docs").Insert(new[]
                {
                    new BsonDocument { ["_id"] = 2 },
                    new BsonDocument { ["_id"] = 3, ["v"] = new BsonArray { new BsonVector(new float[ushort.MaxValue + 1]) } }
                });
                insert.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_DATA_TYPE);
                if (transaction) db.Rollback();
            }

            var write = System.Threading.Tasks.Task.Run(() => hostDocs.Insert(new BsonDocument { ["_id"] = 4 }));
            write.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the refused write released the coordinator");
            clientDocs.Insert(new BsonDocument { ["_id"] = 5 });
            clientDocs.FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 4, 5);
        }

        private sealed class CountingSource : IEnumerable<BsonDocument>, IEnumerator<BsonDocument>
        {
            private readonly IEnumerator<BsonDocument> _source;

            public CountingSource(IEnumerable<BsonDocument> source) => _source = source.GetEnumerator();

            public int Disposed { get; private set; }
            public BsonDocument Current => _source.Current;
            object System.Collections.IEnumerator.Current => this.Current;
            public IEnumerator<BsonDocument> GetEnumerator() => this;
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this;
            public bool MoveNext() => _source.MoveNext();
            public void Reset() => throw new NotSupportedException();

            public void Dispose()
            {
                this.Disposed++;
                _source.Dispose();
            }
        }

        private sealed class FailingSource : IEnumerable<BsonDocument>, IEnumerator<BsonDocument>
        {
            private readonly SourceStep _step;
            private readonly Exception _error;
            private int _index;

            public FailingSource(SourceStep step, Exception error)
            {
                _step = step;
                _error = error;
            }

            public BsonDocument Current { get; private set; }
            object System.Collections.IEnumerator.Current => this.Current;

            public IEnumerator<BsonDocument> GetEnumerator()
            {
                if (_step == SourceStep.GetEnumerator) throw _error;
                return this;
            }

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this.GetEnumerator();

            public bool MoveNext()
            {
                if (_index == 0 && _step == SourceStep.FirstDocument || _index == 1 && _step == SourceStep.SecondDocument) throw _error;
                this.Current = new BsonDocument { ["_id"] = 10 + _index };
                return _index++ < 2;
            }

            public void Reset() => throw new NotSupportedException();

            public void Dispose()
            {
                if (_step == SourceStep.Dispose) throw _error;
            }
        }
    }
}
#endif
