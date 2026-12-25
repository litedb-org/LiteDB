#if !NETFRAMEWORK
#pragma warning disable LITEDB_EXPERIMENTAL_COORDINATOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>The file storage, and the first error, on a client of the experimental coordinator.</summary>
    [Collection(CoordinatorPlatform_Tests.Collection)]
    public class Issue2803Coordinator_Tests
    {
        /// <summary>File writes call the engine from inside the input of a statement, which waits at the coordinator.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Client_writes_replaces_and_deletes_files(bool transaction)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var db = new LiteDatabase(client, disposeOnClose: false);
            using var other = new LiteDatabase(host, disposeOnClose: false);
            host.IsCoordinator.Should().BeTrue();
            var content = Enumerable.Range(0, LiteFileStream<string>.MAX_CHUNK_SIZE + 1000).Select(i => (byte)(i * 7)).ToArray();
            other.FileStorage.Upload("old", "old.bin", new MemoryStream(new byte[300]));
            if (transaction) db.BeginTrans().Should().BeTrue();

            using (var stream = db.FileStorage.OpenWrite("new", "new.bin")) stream.Write(content, 0, content.Length);
            using (var stream = db.FileStorage.OpenWrite("old", "opened.bin")) stream.Write(content, 0, content.Length);
            db.FileStorage.Upload("new", "uploaded.bin", new MemoryStream(content, 0, 500));
            db.FileStorage.SetMetadata("old", new BsonDocument { ["kept"] = true }).Should().BeTrue();
            db.FileStorage.Upload("gone", "gone.bin", new MemoryStream(content));
            db.FileStorage.Delete("gone").Should().BeTrue();
            if (transaction) db.Commit().Should().BeTrue();

            byte[] Read(string id)
            {
                using var target = new MemoryStream();
                other.FileStorage.Download(id, target);
                return target.ToArray();
            }
            Read("old").Should().Equal(content);
            Read("new").Should().Equal(content.Take(500));
            other.FileStorage.FindById("old").Filename.Should().Be("opened.bin");
            other.FileStorage.FindById("old").Metadata["kept"].AsBoolean.Should().BeTrue();
            other.FileStorage.Exists("gone").Should().BeFalse();
            other.GetCollection("_chunks").Count().Should().Be(3);
        }

        /// <summary>
        /// The statement fails and then the end of its input, or the input fails and the coordinator is gone: the caller
        /// sees the first error.
        /// </summary>
        [Theory]
        [InlineData("end")]
        [InlineData("coordinator")]
        public void First_error_of_a_client_is_what_the_caller_sees(string then)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            var row = new BsonDocument { ["_id"] = 1 };
            client.Insert("rows", new[] { row }, BsonAutoId.Int32);
            var first = new IOException("injected failure of the input");
            var end = new InvalidOperationException("injected failure of its end");
            IEnumerable<BsonDocument> Input()
            {
                yield return new BsonDocument { ["_id"] = 2 };
                host.CrashCoordinator();
                throw first;
            }
            IEnumerable<BsonDocument> Duplicate()
            {
                try { yield return new BsonDocument { ["_id"] = 1 }; }
                finally { throw end; }
            }

            if (then == "end")
            {
                var duplicate = Record.Exception(() => client.Insert("rows", Duplicate(), BsonAutoId.Int32));
                duplicate.Should().BeOfType<LiteException>().Which.Message.Should().Contain("duplicate");
                duplicate.Data["LiteDB.InputRelease"].Should().BeSameAs(end);
            }
            else
            {
                client.BeginTrans().Should().BeTrue();
                Record.Exception(() => client.Insert("rows", Input(), BsonAutoId.Int32)).Should().BeSameAs(first);
                first.Data["LiteDB.StatementRollback"].Should().BeAssignableTo<IOException>();
                client.Commit().Should().BeFalse("the transaction ended with the coordinator");
            }

            client.Insert("rows", new[] { new BsonDocument { ["_id"] = 3 } }, BsonAutoId.Int32).Should().Be(1);
            using var db = new LiteDatabase(client, disposeOnClose: false);
            db.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 3);
        }

        /// <summary>
        /// A document or an error text that is not valid UTF-16 cannot be sent. The statement ends all the same: the next
        /// writes are not part of it, and are there after a reopen.
        /// </summary>
        [Theory]
        [InlineData("document", false)]
        [InlineData("document", true)]
        [InlineData("error", false)]
        [InlineData("error", true)]
        public void Text_that_cannot_be_sent_ends_the_statement_of_a_client(string bad, bool transaction)
        {
            const string Half = "half an emoji \uD83D";
            var first = new FormatException(Half);
            using var file = new TempFile();
            using (var host = new CoordinatedEngine(file.Filename))
            using (var client = new CoordinatedEngine(file.Filename))
            {
                client.Insert("rows", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
                if (transaction) client.BeginTrans().Should().BeTrue();
                IEnumerable<BsonDocument> Input()
                {
                    yield return new BsonDocument { ["_id"] = 2 };
                    if (bad == "error") throw first;
                    yield return new BsonDocument { ["_id"] = 3, ["text"] = Half };
                }

                var failure = Record.Exception(() => client.Insert("rows", Input(), BsonAutoId.Int32));

                if (bad == "error") failure.Should().BeSameAs(first);
                else failure.Should().BeOfType<System.Text.EncoderFallbackException>();
                if (transaction) client.Commit().Should().BeFalse("the failed statement ended it");
                client.Insert("rows", new[] { new BsonDocument { ["_id"] = 4 } }, BsonAutoId.Int32).Should().Be(1);
                host.Insert("rows", new[] { new BsonDocument { ["_id"] = 5 } }, BsonAutoId.Int32).Should().Be(1);
            }
            using var db = new LiteDatabase(file.Filename);
            db.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 4, 5);
        }

        /// <summary>A read from the documents sees what the statement has written, as with a local engine.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Reads_from_the_documents_of_a_statement_see_its_writes(bool remote)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var db = new LiteDatabase(remote ? client : host, disposeOnClose: false);
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            var counts = new List<int>();
            IEnumerable<BsonDocument> Input()
            {
                yield return new BsonDocument { ["_id"] = 2 };
                counts.Add(db.GetCollection("rows").Count());
                db.GetCollection("others").Insert(new BsonDocument { ["_id"] = 1 });
                counts.Add(db.GetCollection("others").Count());
            }

            db.GetCollection("rows").Insert(Input()).Should().Be(1);

            counts.Should().Equal(2, 1);
            var before = client.DirectReads;
            db.GetCollection("rows").Count().Should().Be(2);
            if (remote) client.DirectReads.Should().BeGreaterThan(before, "later reads use a snapshot again");
        }

        /// <summary>An interrupt cuts off a call from the documents: that ends this thread's statement, not the work of others.</summary>
        [Fact]
        public void Interrupted_call_from_the_documents_leaves_other_threads_alone()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            client.Insert("rows", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            client.BeginTrans().Should().BeTrue();
            client.Insert("mine", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            IEnumerable<BsonDocument> Input()
            {
                yield return new BsonDocument { ["_id"] = 2 };
                System.Threading.Thread.CurrentThread.Interrupt();
                client.Insert("others", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            }
            Exception failure = null;
            var thread = new System.Threading.Thread(() => failure = Record.Exception(() => client.Insert("rows", Input(), BsonAutoId.Int32)));

            thread.Start();
            thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();

            client.Commit().Should().BeTrue("the coordinator is healthy");
            if (failure != null) failure.Should().BeOfType<System.Threading.ThreadInterruptedException>();
            using var db = new LiteDatabase(host, disposeOnClose: false);
            db.GetCollection("mine").Count().Should().Be(1);
            db.GetCollection("rows").Count().Should().Be(failure != null ? 1 : 2);
        }
    }
}
#endif
