#if !NETFRAMEWORK
#pragma warning disable LITEDB_EXPERIMENTAL_COORDINATOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using LiteDB.Vector;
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

        /// <summary>
        /// An interrupt cuts off a call from the documents: that ends this thread's statement, also when the documents go on,
        /// and not the work of others.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Interrupted_call_from_the_documents_leaves_other_threads_alone(bool goesOn)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            client.Insert("rows", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            client.BeginTrans().Should().BeTrue();
            client.Insert("mine", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            ThreadInterruptedException interrupt = null;
            Exception later = null;
            void CutOff()
            {
                Thread.CurrentThread.Interrupt();
                // A call whose answer is there already does not wait, and so is not interrupted.
                for (var id = 1; id <= 100000; id++) client.Insert("others", new[] { new BsonDocument { ["_id"] = id } }, BsonAutoId.Int32);
            }
            IEnumerable<BsonDocument> Input()
            {
                yield return new BsonDocument { ["_id"] = 2 };
                try { CutOff(); }
                catch (ThreadInterruptedException error)
                {
                    interrupt = error;
                    if (!goesOn) throw;
                    later = Record.Exception(() => client.Insert("later", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32));
                }
                yield return new BsonDocument { ["_id"] = 3 };
            }

            var failure = OnThread(() => client.Insert("rows", Input(), BsonAutoId.Int32));

            client.Commit().Should().BeTrue("the coordinator is healthy");
            interrupt.Should().NotBeNull();
            if (goesOn) failure.Should().BeOfType<LiteException>().Which.Message.Should().Contain("cut off");
            else failure.Should().BeSameAs(interrupt);
            using var db = new LiteDatabase(host, disposeOnClose: false);
            db.GetCollection("mine").Count().Should().Be(1);
            db.GetCollection("rows").Count().Should().Be(1);
            db.GetCollection("others").Count().Should().Be(0);
            db.GetCollection("later").Count().Should().Be(0);
            if (goesOn) later.Should().BeOfType<LiteException>().Which.Message.Should().Contain("cut off");
        }

        /// <summary>What the end of the documents of a failed statement writes is not saved, as with a local engine.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void End_of_the_documents_of_a_failed_statement_saves_nothing(bool throughClient)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            host.Insert("rows", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            var engine = throughClient ? client : host;
            IEnumerable<BsonDocument> Input(int id)
            {
                try { yield return new BsonDocument { ["_id"] = id }; }
                finally { engine.Insert("log", new[] { new BsonDocument { ["_id"] = id } }, BsonAutoId.Int32); }
            }

            var failure = Record.Exception(() => engine.Insert("rows", Input(1), BsonAutoId.Int32));

            failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
            using var db = new LiteDatabase(host, disposeOnClose: false);
            db.GetCollection("log").Count().Should().Be(0);
            engine.Insert("rows", Input(2), BsonAutoId.Int32).Should().Be(1);
            db.GetCollection("log").Count().Should().Be(1);
        }

        /// <summary>The envelope of a message does not count for the depth of a document.</summary>
        [Fact]
        public void Deepest_document_passes_the_coordinator()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            static BsonDocument Nested(int id, int depth)
            {
                var document = new BsonDocument { ["_id"] = id };
                for (var i = 1; i < depth; i++) document = new BsonDocument { ["_id"] = id, ["n"] = document };
                return document;
            }

            client.Insert("rows", new[] { Nested(1, 256) }, BsonAutoId.Int32).Should().Be(1);
            client.BeginTrans().Should().BeTrue();
            using (var rows = client.Query("rows", new Query())) rows.Read().Should().BeTrue();
            client.Insert("rows", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32);
            client.Commit().Should().BeTrue();

            host.Pragma("USER_VERSION").AsInt32.Should().Be(0);
            using var db = new LiteDatabase(client, disposeOnClose: false);
            db.GetCollection("rows").Count().Should().Be(2);
        }

        /// <summary>An answer that is too large to send fails that call: the coordinator and the session go on.</summary>
        [Fact]
        public void Answer_that_is_too_large_does_not_stop_the_coordinator()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            // The largest document that a database takes: its answer has a frame around it.
            var row = new BsonDocument { ["_id"] = 1, ["text"] = "" };
            row["text"] = new string('x', Constants.MAX_DOCUMENT_SIZE - row.GetBytesCount(true));
            host.Insert("rows", new[] { row }, BsonAutoId.Int32);
            client.BeginTrans().Should().BeTrue();

            var failure = Record.Exception(() => client.Query("rows", new Query()).ToList());

            failure.Should().BeOfType<LiteException>().Which.Message.Should().Contain("could not be sent");
            client.Rollback().Should().BeTrue();
            client.Insert("rows", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32).Should().Be(1);
        }

        /// <summary>The documents fail while an interrupt is pending: the error is theirs, and the interrupt comes next.</summary>
        [Fact]
        public void Interrupt_does_not_hide_why_the_documents_of_a_client_failed()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            var first = new FormatException("the documents failed");
            IEnumerable<BsonDocument> Input()
            {
                // Rolling these back takes the coordinator a moment.
                for (var id = 1; id <= 3000; id++) yield return new BsonDocument { ["_id"] = id };
                Thread.CurrentThread.Interrupt();
                throw first;
            }
            Exception next = null;

            var failure = OnThread(() =>
            {
                try { client.Insert("rows", Input(), BsonAutoId.Int32); }
                finally { next = Record.Exception(() => Thread.Sleep(1)); }
            });

            failure.Should().BeSameAs(first);
            next.Should().BeOfType<ThreadInterruptedException>();
            client.Insert("rows", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32).Should().Be(1);
            using var db = new LiteDatabase(host, disposeOnClose: false);
            db.GetCollection("rows").Count().Should().Be(1);
        }

        /// <summary>A client goes away in the middle of its statement: the coordinator rolls that back and serves the others.</summary>
        [Fact]
        public void Client_that_closes_in_its_statement_does_not_stop_the_coordinator()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var other = new CoordinatedEngine(file.Filename);
            var client = new CoordinatedEngine(file.Filename);
            host.Insert("rows", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            IEnumerable<BsonDocument> Input()
            {
                yield return new BsonDocument { ["_id"] = 2 };
                client.Dispose();
                yield return new BsonDocument { ["_id"] = 3 };
            }

            Record.Exception(() => client.Insert("rows", Input(), BsonAutoId.Int32)).Should().NotBeNull();

            other.Insert("rows", new[] { new BsonDocument { ["_id"] = 4 } }, BsonAutoId.Int32).Should().Be(1);
            host.IsCoordinator.Should().BeTrue();
            host.Insert("rows", new[] { new BsonDocument { ["_id"] = 5 } }, BsonAutoId.Int32).Should().Be(1);
            using var db = new LiteDatabase(host, disposeOnClose: false);
            db.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 4, 5);
        }

        /// <summary>A null document fails the statement, as with a local engine. It is not the end of the documents.</summary>
        [Theory]
        [InlineData("insert")]
        [InlineData("update")]
        [InlineData("upsert")]
        public void Null_document_of_a_client_fails_the_statement(string statement)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            client.Insert("rows", new[] { new BsonDocument { ["_id"] = 1 }, new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32);
            var offset = statement == "update" ? 0 : 2;
            var documents = new[] { new BsonDocument { ["_id"] = 1 + offset, ["new"] = true }, null, new BsonDocument { ["_id"] = 2 + offset, ["new"] = true } };

            Record.Exception(() => statement == "insert" ? client.Insert("rows", documents, BsonAutoId.Int32) :
                statement == "update" ? client.Update("rows", documents) : client.Upsert("rows", documents, BsonAutoId.Int32)).Should().NotBeNull();

            using var db = new LiteDatabase(client, disposeOnClose: false);
            db.GetCollection("rows").FindAll().Select(x => x.ToString()).Should().Equal("{\"_id\":1}", "{\"_id\":2}");
        }

        /// <summary>What cannot be read over the pipe is read by the client itself, also as the input of a statement.</summary>
        [Fact]
        public void Vector_query_can_be_the_input_of_a_statement_of_a_client()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var db = new LiteDatabase(client, disposeOnClose: false);
            var source = db.GetCollection("source");
            source.Insert(Enumerable.Range(1, 5).Select(id => new BsonDocument { ["_id"] = id, ["v"] = new BsonVector(new[] { 1f, id }) }));

            var copied = db.GetCollection("target").Insert(source.Query().WhereNear("$.v", new[] { 1f, 1f }, 10).ToEnumerable());

            copied.Should().Be(5);
            db.GetCollection("target").Count().Should().Be(5);
        }

        /// <summary>A file name belongs to the process that asks: the coordinator could have another working directory.</summary>
        [Fact]
        public void File_can_be_the_input_of_a_statement_of_a_client()
        {
            var export = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("n") + ".json").Replace('\\', '/');
            File.WriteAllText(export, "[{\"_id\":1},{\"_id\":2}]");
            try
            {
                using var file = new TempFile();
                using var host = new CoordinatedEngine(file.Filename);
                using var client = new CoordinatedEngine(file.Filename);
                using var db = new LiteDatabase(client, disposeOnClose: false);
                db.GetCollection("target").Insert(new BsonDocument { ["_id"] = 9 });
                long remote = 0;

                db.GetCollection("target").Insert(db.GetCollection("$file('" + export + "')").FindAll().Select(row =>
                {
                    remote = client.IpcReads;
                    return row;
                })).Should().Be(2);

                remote.Should().Be(0);
                db.GetCollection("target").Count().Should().Be(3);
            }
            finally { File.Delete(export); }
        }

        /// <summary>
        /// The documents of a statement go on after the coordinator is lost, or after a request of theirs could not be sent.
        /// What they write is saved with the statement or not at all.
        /// </summary>
        [Theory]
        [InlineData("lost")]
        [InlineData("lost before a read")]
        [InlineData("too large")]
        public void Writes_of_the_documents_are_not_saved_without_their_statement(string how)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var db = new LiteDatabase(client, disposeOnClose: false);
            client.Insert("rows", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            Exception swallowed = null, second = null;
            IEnumerable<BsonDocument> Input()
            {
                yield return new BsonDocument { ["_id"] = 2 };
                if (how != "too large") host.CrashCoordinator();
                swallowed = Record.Exception(() =>
                {
                    if (how == "too large") client.Delete("rows", new BsonValue[] { new string('x', 17 * 1024 * 1024) });
                    else if (how == "lost") client.Insert("others", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
                    else db.GetCollection("rows").Count();
                });
                second = Record.Exception(() => client.Insert("others", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32));
                yield return new BsonDocument { ["_id"] = 3 };
            }

            var failure = Record.Exception(() => client.Insert("rows", Input(), BsonAutoId.Int32));

            swallowed.Should().NotBeNull();
            if (how == "too large")
            {
                second.Should().BeNull();
                failure.Should().BeNull();
            }
            else
            {
                second.Should().BeOfType<LiteException>().Which.Message.Should().Contain("cut off");
                failure.Should().NotBeNull();
            }
            client.Insert("rows", new[] { new BsonDocument { ["_id"] = 4 } }, BsonAutoId.Int32).Should().Be(1);
            db.GetCollection("rows").Count().Should().Be(how == "too large" ? 4 : 2);
            db.GetCollection("others").Count().Should().Be(how == "too large" ? 1 : 0);
        }

        /// <summary>A request that is too large to send fails alone.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Message_that_is_too_large_does_not_stop_the_coordinator(bool documents)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            client.Insert("rows", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            var text = new string('x', 17 * 1024 * 1024);

            var failure = Record.Exception(() => documents
                ? client.Insert("rows", new[] { new BsonDocument { ["_id"] = 2 }, new BsonDocument { ["_id"] = 3, ["text"] = text } }, BsonAutoId.Int32)
                : client.Delete("rows", new BsonValue[] { 1, text }));

            failure.Should().BeOfType<LiteException>().Which.Message.Should().Contain("more than the limit");
            client.Insert("rows", new[] { new BsonDocument { ["_id"] = 4 } }, BsonAutoId.Int32).Should().Be(1);
            host.Insert("rows", new[] { new BsonDocument { ["_id"] = 5 } }, BsonAutoId.Int32).Should().Be(1);
            using var db = new LiteDatabase(host, disposeOnClose: false);
            db.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 4, 5);
        }

        private static Exception OnThread(Action action)
        {
            Exception failure = null;
            var thread = new Thread(() => failure = Record.Exception(action));
            thread.Start();
            thread.Join(TimeSpan.FromSeconds(60)).Should().BeTrue();
            return failure;
        }
    }
}
#endif
