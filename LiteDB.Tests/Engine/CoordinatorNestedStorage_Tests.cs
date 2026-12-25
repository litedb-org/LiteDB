#if !NETFRAMEWORK
#pragma warning disable LITEDB_EXPERIMENTAL_COORDINATOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Coordinated;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>File storage of a client, and the depth to which its sources can nest calls.</summary>
    [Collection(CoordinatorPlatform_Tests.Collection)]
    public class CoordinatorNestedStorage_Tests
    {
        private static BsonDocument Doc(int id) => new BsonDocument { ["_id"] = id };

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

        private static EngineSettings Marking(TempFile file, string mark) => new EngineSettings
        {
            Filename = file.Filename,
            ReadTransform = (collection, value) =>
            {
                if (!(value is BsonDocument document)) return value;
                var marked = new BsonDocument(document.ToDictionary(x => x.Key, x => x.Value));
                if (document.ContainsKey("by")) marked["by"] = document["by"].AsString + mark + collection;
                return marked;
            }
        };

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Reads_of_a_client_use_its_own_read_transform_wherever_they_run(bool transaction)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(Marking(file, "host "));
            using var client = new CoordinatedEngine(Marking(file, "client "));
            client.IsCoordinator.Should().BeFalse();
            using var db = new LiteDatabase(client, disposeOnClose: false);
            var docs = db.GetCollection("docs");
            docs.Insert(Enumerable.Range(1, 3).Select(id => new BsonDocument { ["_id"] = id, ["by"] = "" }));
            var seen = new List<string>();
            if (transaction) db.BeginTrans();
            db.GetCollection("others").Insert(Enumerable.Range(1, 3).Select(id =>
            {
                seen.Add(docs.FindById(id)["by"].AsString);
                return Doc(id);
            }));
            if (transaction) db.Commit();
            seen.Should().Equal("client docs", "client docs", "client docs");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Queries_of_a_client_with_a_read_transform_return_what_an_engine_returns(bool transaction)
        {
            using var file = new TempFile();
            using var hosted = new TempFile();
            using var direct = new LiteDatabase(new LiteEngine(Marking(file, "x ")));
            using var host = new CoordinatedEngine(Marking(hosted, "x "));
            using var client = new CoordinatedEngine(Marking(hosted, "x "));
            client.IsCoordinator.Should().BeFalse();
            using var db = new LiteDatabase(client, disposeOnClose: false);

            string[] results(ILiteDatabase database)
            {
                var docs = database.GetCollection<Entity>("docs");
                docs.Insert(Enumerable.Range(1, 3).Select(id => new Entity { Id = id, by = "n", List = new List<int> { id, 7 } }));
                if (transaction) database.BeginTrans().Should().BeTrue();
                var found = new List<string>
                {
                    string.Join(",", docs.Query().OrderBy(x => x.Id).Select(x => x.List).ToList().Select(x => string.Join("-", x))),
                    string.Join(",", docs.Query().OrderBy(x => x.Id).Select(x => x.by).ToList()),
                    docs.Query().Where(x => x.Id == 2).Select(x => new { x.by, x.List }).First().ToString(),
                    docs.Max(x => x.Id).ToString(),
                    docs.Count().ToString()
                };
                foreach (var sql in new[] { "SELECT $ FROM docs", "SELECT $ INTO copy FROM docs", "SELECT $ FROM copy", "SELECT by, _id FROM docs WHERE _id > 1",
                    "SELECT COUNT(*) AS n, FIRST(*.by) AS by FROM docs", "SELECT { by: 'plan' } FROM docs LIMIT 1",
                    "SELECT $ FROM docs WHERE _id = 2 FOR UPDATE", "SELECT $ FROM docs WHERE _id = 9" })
                {
                    using var reader = database.Execute(sql);
                    found.Add(reader.Collection + " " + reader.HasValues);
                    if (reader.Current is BsonDocument && !sql.Contains("INTO")) found.Add(reader["by"].ToString());
                    while (reader.Read()) found.Add(JsonSerializer.Serialize(reader.Current));
                }
                if (transaction) database.Commit().Should().BeTrue();
                return found.ToArray();
            }

            results(db).Should().Equal(results(direct));
        }

        public class Entity
        {
            public int Id { get; set; }
            public string by { get; set; }
            public List<int> List { get; set; }
        }

        [Fact]
        public void The_read_transform_of_a_client_runs_only_for_documents_that_are_read()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            var calls = 0;
            using var client = new CoordinatedEngine(new EngineSettings { Filename = file.Filename, ReadTransform = (collection, value) => { calls++; return value; } });
            using var db = new LiteDatabase(client, disposeOnClose: false);
            var docs = db.GetCollection("docs");
            docs.Insert(new[] { Doc(1), Doc(2), Doc(3) });
            db.BeginTrans();
            using (var reader = db.Execute("SELECT $ FROM docs"))
            {
                calls.Should().Be(1);
                reader.Read().Should().BeTrue();
                reader.Current["_id"].AsInt32.Should().Be(1);
                calls.Should().Be(1);
                reader.Read().Should().BeTrue();
                reader.Current["_id"].AsInt32.Should().Be(2);
                calls.Should().Be(2);
            }
            db.Commit();
        }

#if DEBUG || TESTING
        [Theory]
        [InlineData("commit", "*outcome is unknown*")]
        [InlineData("insert", "*transaction was aborted*")]
        public void A_commit_whose_reply_is_lost_is_not_reported_as_aborted(string lost, string message)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var db = new LiteDatabase(client, disposeOnClose: false);
            var docs = db.GetCollection("docs");
            docs.Insert(Doc(1));
            db.BeginTrans().Should().BeTrue();
            // The collection of these tests runs alone, so no other coordinator meets the hook.
            CoordinatorHost.BeforeReply = operation => { if (operation == lost) throw new EndOfStreamException(); };
            try
            {
                Action write = () => { docs.Insert(Doc(2)); db.Commit(); };
                write.Should().Throw<LiteException>().WithMessage(message);
            }
            finally { CoordinatorHost.BeforeReply = null; }
            docs.Count().Should().Be(lost == "commit" ? 2 : 1);
            db.BeginTrans().Should().BeTrue("the lost transaction has ended");
            db.Rollback();
        }

        [Fact]
        public void A_transaction_belongs_to_the_coordinator_that_began_it()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var db = new LiteDatabase(client, disposeOnClose: false);
            var docs = db.GetCollection("docs");
            docs.Insert(Doc(1));
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
            var roleLock = typeof(CoordinatedEngine).GetField("_roleLock", hidden).GetValue(client);
            var lost = typeof(CoordinatedEngine).GetMethod("Lost", hidden);
            using var answering = new ManualResetEventSlim();
            using var locked = new ManualResetEventSlim();
            using var begun = new ManualResetEventSlim();
            Exception error = null;
            var thread = new Thread(() => error = Record.Exception(() =>
            {
                db.BeginTrans().Should().BeTrue();
                begun.Set();
                docs.Insert(Doc(2));
            })) { IsBackground = true };
            CoordinatorHost.BeforeReply = operation =>
            {
                if (operation != "begin") return;
                answering.Set();
                locked.Wait(TimeSpan.FromSeconds(60));
            };
            try
            {
                thread.Start();
                answering.Wait(TimeSpan.FromSeconds(60)).Should().BeTrue();
                // This thread takes the coordinator for lost while the other one receives its answer.
                lock (roleLock)
                {
                    locked.Set();
                    // BeginTrans must not need the lock to learn which coordinator answered.
                    begun.Wait(TimeSpan.FromSeconds(5));
                    lost.Invoke(client, new object[] { client.ClientForTests });
                }
                thread.Join(TimeSpan.FromSeconds(60)).Should().BeTrue();
            }
            finally { CoordinatorHost.BeforeReply = null; }

            error.Should().BeOfType<LiteException>().Which.Message.Should().Contain("transaction was aborted");
            docs.Count().Should().Be(1);
        }

        [Fact]
        public void A_transaction_does_not_go_on_in_a_new_session_while_another_thread_gives_up_the_client()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var db = new LiteDatabase(client, disposeOnClose: false);
            var docs = db.GetCollection("docs");
            docs.Insert(Doc(1));
            db.BeginTrans().Should().BeTrue();
            docs.Insert(Doc(2));

            // The state inside CoordinatorClient.Dispose after it has closed the sessions, before it is done.
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
            var connection = client.ClientForTests;
            var sessions = typeof(CoordinatorClient).GetField("_sessions", hidden).GetValue(connection);
            typeof(CoordinatorClient).GetField("_disposed", hidden).SetValue(connection, 1);
            ((IDisposable)sessions.GetType().GetProperty("Value").GetValue(sessions)).Dispose();
            Action delete = () => docs.Delete(1);
            delete.Should().Throw<LiteException>().WithMessage("*transaction was aborted*");
            ((IDisposable)sessions).Dispose();

            docs.FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1);
        }

        [Theory]
        [InlineData("insert")]
        [InlineData("delete")]
        [InlineData("query")]
        public void An_interrupted_call_ends_the_transaction_of_its_thread(string operation)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var db = new LiteDatabase(client, disposeOnClose: false);
            var docs = db.GetCollection("docs");
            docs.Insert(Doc(1));
            using var answering = new ManualResetEventSlim();
            using var interrupted = new ManualResetEventSlim();
            Exception first = null, next = null;
            var thread = new Thread(() =>
            {
                db.BeginTrans();
                docs.Insert(Doc(2));
                CoordinatorHost.BeforeReply = running =>
                {
                    if (running != operation) return;
                    answering.Set();
                    interrupted.Wait(TimeSpan.FromSeconds(60));
                };
                first = Record.Exception(() =>
                {
                    if (operation == "insert") docs.Insert(Doc(3));
                    else if (operation == "delete") docs.Delete(2);
                    else docs.FindById(2);
                });
                CoordinatorHost.BeforeReply = null;
                interrupted.Set();
                next = Record.Exception(() => docs.Delete(1));
            }) { IsBackground = true };
            try
            {
                thread.Start();
                answering.Wait(TimeSpan.FromSeconds(60)).Should().BeTrue();
                thread.Interrupt();
                thread.Join(TimeSpan.FromSeconds(60)).Should().BeTrue();
            }
            finally { CoordinatorHost.BeforeReply = null; }

            first.Should().BeOfType<ThreadInterruptedException>();
            next.Should().BeOfType<LiteException>().Which.Message.Should().Contain("transaction was aborted");
            docs.FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1);
        }

        [Fact]
        public void A_client_that_another_thread_gave_up_is_replaced()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var db = new LiteDatabase(client, disposeOnClose: false);
            var docs = db.GetCollection("docs");
            docs.Insert(Doc(1));
            client.ClientForTests.Dispose();
            docs.Count().Should().Be(1);
            client.ClientForTests.Dispose();
            client.Pragma("USER_VERSION").AsInt32.Should().Be(0);
            client.ClientForTests.Dispose();
            Action write = () => docs.Insert(Doc(2));
            write.Should().Throw<LiteException>().WithMessage("*outcome is unknown*");
            docs.Insert(Doc(2));
        }
#endif

        [Theory]
        [InlineData("delete", "throws")]
        [InlineData("delete", "goes on")]
        [InlineData("delete", "passes on")]
        [InlineData("commit", "throws")]
        [InlineData("rollback", "throws")]
        public void A_source_cannot_hide_that_the_transaction_is_lost(string nested, string then)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var db = new LiteDatabase(client, disposeOnClose: false);
            var docs = db.GetCollection("docs");
            docs.Insert(Doc(1));
            db.BeginTrans().Should().BeTrue();
            docs.Insert(Doc(2));

            Action insert = () => docs.Insert(Source());
            var error = Record.Exception(insert);
            Action next = () => docs.Delete(1);
            if (then == "throws")
            {
                error.Should().BeOfType<InvalidOperationException>();
                next.Should().Throw<LiteException>().WithMessage("*transaction was aborted*");
            }
            else
            {
                error.Should().BeOfType<LiteException>().Which.Message.Should().Contain("transaction was aborted");
            }
            docs.FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1);

            // The caller knows it now, once: a new transaction starts at once.
            db.BeginTrans().Should().BeTrue();
            docs.Insert(Doc(5));
            db.Commit().Should().BeTrue();
            docs.Count().Should().Be(2);

            IEnumerable<BsonDocument> Source()
            {
                yield return Doc(3);
                host.CrashCoordinator();
                try
                {
                    if (nested == "delete") docs.Delete(1);
                    else if (nested == "commit") db.Commit();
                    else db.Rollback();
                }
                catch (LiteException) when (then != "passes on") { }
                if (then == "throws") throw new InvalidOperationException("of the source");
                yield return Doc(4);
            }
        }

        [Fact]
        public void A_client_replaces_a_file_without_its_own_read_transform()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(new EngineSettings
            {
                Filename = file.Filename,
                ReadTransform = (collection, value) => value is BsonDocument document && document.ContainsKey("data")
                    ? new BsonDocument { ["_id"] = document["_id"], ["data"] = new byte[document["data"].AsBinary.Length] }
                    : value
            });
            client.IsCoordinator.Should().BeFalse();
            using var db = new LiteDatabase(client, disposeOnClose: false);
            var content = Enumerable.Repeat((byte)7, LiteFileStream<string>.MAX_CHUNK_SIZE + 5).ToArray();
            db.FileStorage.Upload("file", "old.bin", new MemoryStream(new byte[3]));
            using (var writer = db.FileStorage.OpenWrite("file", "new.bin")) writer.Write(content, 0, content.Length);
            var read = new MemoryStream();
            using (var stored = new LiteDatabase(host, disposeOnClose: false)) stored.FileStorage.Download("file", read);
            read.ToArray().Should().Equal(content);
        }

        [Theory]
        [InlineData(CoordinatorHost.MAX_NESTED_SOURCES, true)]
        [InlineData(CoordinatorHost.MAX_NESTED_SOURCES + 1, false)]
        public void Sources_nested_too_deep_are_refused_by_the_coordinator(int nested, bool accepted)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            client.IsCoordinator.Should().BeFalse();
            using var db = new LiteDatabase(client, disposeOnClose: false);
            var docs = db.GetCollection("docs");
            IEnumerable<BsonDocument> source(int depth)
            {
                yield return Doc(depth);
                if (depth < nested) docs.Insert(source(depth + 1));
            }

            var error = Record.Exception(() => docs.Insert(source(0)));

            if (accepted) error.Should().BeNull();
            else error.Should().BeOfType<LiteException>().Which.Message.Should().Contain("nested deeper");
            docs.Count().Should().Be(accepted ? nested + 1 : 0);

            // The limit is for the depth, not for the number of calls, also after a refusal.
            var others = db.GetCollection("others");
            docs.Insert(Enumerable.Range(1000, CoordinatorHost.MAX_NESTED_SOURCES + 1).Select(id =>
            {
                others.Insert(Doc(id));
                return Doc(id);
            }));
            others.Count().Should().Be(CoordinatorHost.MAX_NESTED_SOURCES + 1);
        }
    }
}
#endif
