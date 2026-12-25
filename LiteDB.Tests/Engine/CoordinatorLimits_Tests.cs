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

        // The coordinator waits for the client's next message, so the client must always be able to tell it to stop.
        [Theory]
        [InlineData(20_000_000)]
        [InlineData(1)]
        public void Failing_source_of_a_client_blocks_nobody_whatever_its_error_text(int length)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var hostDb = new LiteDatabase(host, disposeOnClose: false);
            using var clientDb = new LiteDatabase(client, disposeOnClose: false);
            // Half of a surrogate pair cannot be encoded.
            var text = new string('x', length) + "\uD800";

            IEnumerable<BsonDocument> Source()
            {
                yield return new BsonDocument { ["_id"] = 1 };
                throw new InvalidOperationException(text);
            }

            var error = Record.Exception(() => clientDb.GetCollection("docs").Insert(Source()));
            (error is InvalidOperationException && error.Message == text).Should().BeTrue("the caller gets its own error");

            var write = System.Threading.Tasks.Task.Run(() => hostDb.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 }));
            write.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the failed write released the coordinator");
            clientDb.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 3 });
            clientDb.GetCollection("docs").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(2, 3);
        }

        // The oracle is the host, which runs the same calls on its own engine.
        [Theory]
        [InlineData("UPDATE docs SET v = @value WHERE _id = 1")]
        [InlineData("SELECT { v: @value } INTO copy FROM docs")]
        public void Refused_write_ends_the_transaction_of_a_client_as_it_does_on_the_host(string sql)
        {
            var value = new BsonDocument { ["value"] = new BsonVector(new float[ushort.MaxValue + 1]) };
            Script(true).Should().Equal(Script(false));

            List<string> Script(bool remote)
            {
                using var file = new TempFile();
                using var host = new CoordinatedEngine(file.Filename);
                using var client = new CoordinatedEngine(file.Filename);
                using var hostDb = new LiteDatabase(host, disposeOnClose: false);
                using var clientDb = new LiteDatabase(client, disposeOnClose: false);
                hostDb.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                var db = remote ? clientDb : hostDb;
                var docs = db.GetCollection("docs");

                var log = new List<string> { db.BeginTrans().ToString() };
                docs.Insert(new BsonDocument { ["_id"] = 2 });
                Action write = () => db.Execute(sql, value).ToList();
                log.Add(write.Should().Throw<LiteException>().Which.Message);
                docs.Insert(new BsonDocument { ["_id"] = 3 });
                log.Add(db.Commit().ToString());
                log.AddRange(hostDb.GetCollection("docs").FindAll().Select(x => x.ToString()));
                log.AddRange(hostDb.GetCollectionNames());
                return log;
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

            // A peer without this check may still send one: that ends its session, not the process.
            var header = BitConverter.GetBytes(Constants.MAX_DOCUMENT_SIZE + 1);
            Action read = () => CoordinatorProtocol.Read(new MemoryStream(header));
            read.Should().Throw<IOException>();
        }

        [Fact]
        public void Chunks_of_tiny_and_of_huge_rows_fit_into_a_message()
        {
            var tiny = new BsonDocument();
            var chunks = CoordinatorProtocol.Chunk(new BsonArray(Enumerable.Repeat(tiny, 1_000_000)));
            chunks.Sum(x => x.Count).Should().Be(1_000_000);
            chunks.Should().OnlyContain(x => x.GetBytesCount(true) <= CoordinatorProtocol.MaxRowChunkBytes + 5);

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
    }
}
#endif
