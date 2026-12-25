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
    /// Experimental coordinator mode within one process: every engine instance is a
    /// separate participant, so the first becomes the coordinator and later ones are
    /// clients talking to it over the named pipe exactly as other processes would.
    /// </summary>
    [Collection(CoordinatorPlatform_Tests.Collection)]
    public class Coordinator_Tests
    {
        public class Item
        {
            public int Id { get; set; }
            public string Name { get; set; }
            public int Value { get; set; }
        }

        [Fact]
        public void Clients_write_through_the_coordinator_and_read_the_files_directly()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            host.IsCoordinator.Should().BeTrue();
            client.IsCoordinator.Should().BeFalse();
            using var hostDb = new LiteDatabase(host, disposeOnClose: false);
            using var clientDb = new LiteDatabase(client, disposeOnClose: false);

            var items = clientDb.GetCollection<Item>("items");
            var created = Enumerable.Range(0, 50).Select(i => new Item { Name = "n" + i, Value = i }).ToList();
            items.Insert(created).Should().Be(50);
            created.Select(x => x.Id).Should().OnlyHaveUniqueItems().And.NotContain(0, "generated ids reach the caller's entities");
            items.EnsureIndex(x => x.Name).Should().BeTrue();

            var before = client.DirectReads;
            items.FindOne(x => x.Name == "n7").Id.Should().Be(created[7].Id);
            client.DirectReads.Should().BeGreaterThan(before, "a read outside a transaction uses a direct snapshot");

            created[3].Value = 300;
            items.Update(created[3]).Should().BeTrue();
            items.Delete(created[4].Id).Should().BeTrue();
            items.UpdateMany(x => new Item { Id = x.Id, Name = x.Name, Value = x.Value + 1000 }, x => x.Value < 3).Should().Be(3);
            items.DeleteMany(x => x.Value == 10).Should().Be(1);
            items.Upsert(new Item { Id = created[5].Id, Name = "five", Value = 5 }).Should().BeFalse();
            var fresh = new Item { Name = "fresh", Value = 99 };
            items.Upsert(fresh).Should().BeTrue();
            fresh.Id.Should().NotBe(0);

            var viaClient = items.FindAll().OrderBy(x => x.Id).Select(x => $"{x.Id}:{x.Name}:{x.Value}").ToList();
            var viaHost = hostDb.GetCollection<Item>("items").FindAll().OrderBy(x => x.Id).Select(x => $"{x.Id}:{x.Name}:{x.Value}").ToList();
            viaClient.Should().Equal(viaHost);
            viaClient.Should().HaveCount(49);
            clientDb.GetCollectionNames().Should().Contain("items");
        }

        // The message around a document adds nesting levels that must not count against it (#2981).
        [Fact]
        public void Client_and_coordinator_agree_on_the_deepest_document()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var clientDb = new LiteDatabase(client, disposeOnClose: false);
            var docs = clientDb.GetCollection("docs");

            docs.Insert(NestedDocuments.Create(1, 256));
            docs.Update(NestedDocuments.Create(1, 256)).Should().BeTrue();
            NestedDocuments.Depth(docs.FindById(1)).Should().Be(256);
            clientDb.BeginTrans().Should().BeTrue();
            docs.Upsert(NestedDocuments.Create(2, 256)).Should().BeTrue();
            NestedDocuments.Depth(docs.FindById(2)).Should().Be(256, "a transaction reads through the coordinator");
            clientDb.Commit().Should().BeTrue();

            var circular = new BsonDocument { ["_id"] = 4 };
            circular["self"] = circular;
            foreach (var refused in new[] { NestedDocuments.Create(3, 257), circular })
            {
                Action insert = () => docs.Insert(new[] { new BsonDocument { ["_id"] = 9 }, refused });
                insert.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
                docs.Insert(new BsonDocument { ["_id"] = 9 });
                docs.Delete(9).Should().BeTrue("the session stays usable after a refusal");
            }

            docs.Count().Should().Be(2);
        }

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

        [Fact]
        public void Reply_that_cannot_be_encoded_becomes_an_error_reply()
        {
            var frame = CoordinatorHost.FrameReply(CoordinatorProtocol.Ok(NestedDocuments.Create(1, 200_000)));
            var reply = CoordinatorProtocol.Read(new MemoryStream(frame));
            reply["ok"].AsBoolean.Should().BeFalse();
            reply["code"].AsInt32.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
        }

        [Fact]
        public void Client_transactions_commit_and_roll_back_on_the_coordinator()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var hostDb = new LiteDatabase(host, disposeOnClose: false);
            using var clientDb = new LiteDatabase(client, disposeOnClose: false);
            var clientDocs = clientDb.GetCollection("docs");
            var hostDocs = hostDb.GetCollection("docs");

            clientDb.BeginTrans().Should().BeTrue();
            clientDocs.Insert(Enumerable.Range(1, 3).Select(i => new BsonDocument { ["_id"] = i }));
            clientDocs.Count().Should().Be(3, "a transaction reads its own writes through the coordinator");
            hostDocs.Count().Should().Be(0);
            clientDb.Rollback().Should().BeTrue();
            clientDocs.Count().Should().Be(0);

            clientDb.BeginTrans().Should().BeTrue();
            clientDocs.Insert(new BsonDocument { ["_id"] = 10 });
            clientDb.Commit().Should().BeTrue();
            (hostDocs.FindById(10) != null).Should().BeTrue();
            (clientDocs.FindById(10) != null).Should().BeTrue();
        }

        [Fact]
        public void A_disconnected_client_aborts_its_transaction()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var hostDb = new LiteDatabase(host, disposeOnClose: false);
            using (var client = new CoordinatedEngine(file.Filename))
            using (var clientDb = new LiteDatabase(client, disposeOnClose: false))
            {
                clientDb.BeginTrans();
                clientDb.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            }

            var docs = hostDb.GetCollection("docs");
            docs.Count().Should().Be(0);
            // The collection lock was released with the session.
            docs.Insert(new BsonDocument { ["_id"] = 2 });
            docs.Count().Should().Be(1);
        }

        [Fact]
        public void Finished_sessions_are_not_retained()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            for (var i = 0; i < 5; i++)
            {
                using var client = new CoordinatedEngine(file.Filename);
                using var clientDb = new LiteDatabase(client, disposeOnClose: false);
                clientDb.GetCollection("docs").Insert(new BsonDocument { ["_id"] = i });
            }

            // A session ends once its thread sees the disconnect.
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (host.HostForTests.SessionCount > 0 && DateTime.UtcNow < deadline) System.Threading.Thread.Sleep(20);
            host.HostForTests.SessionCount.Should().Be(0);
        }

        [Fact]
        public void A_direct_snapshot_keeps_its_version_while_the_coordinator_writes_and_checkpoints()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var hostDb = new LiteDatabase(host, disposeOnClose: false);
            var docs = hostDb.GetCollection("docs");
            docs.Insert(Enumerable.Range(0, 500).Select(i => new BsonDocument { ["_id"] = i, ["v"] = 0, ["pad"] = new string('x', 400) }));

            var before = client.DirectReads;
            var seen = 0;
            using (var reader = client.Query("docs", new Query()))
            {
                client.DirectReads.Should().Be(before + 1);
                for (; seen < 100 && reader.Read(); seen++) reader.Current["v"].AsInt32.Should().Be(0);
                docs.UpdateMany("{ _id: $._id, v: 1, pad: $.pad }", "true").Should().Be(500);
                hostDb.Checkpoint();
                while (reader.Read())
                {
                    reader.Current["v"].AsInt32.Should().Be(0, "the reader keeps its registered snapshot");
                    seen++;
                }
            }
            seen.Should().Be(500);
            var opens = client.SnapshotOpens;
            for (var i = 0; i < 3; i++)
            {
                using var reader = client.Query("docs", new Query());
                while (reader.Read()) reader.Current["v"].AsInt32.Should().Be(1);
            }
            client.SnapshotOpens.Should().Be(opens + 1, "without commits in between the cached snapshot is reused");

            // The idle snapshot releases its lease; then the WAL can be checkpointed away.
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (client.HasCachedSnapshot && DateTime.UtcNow < deadline) System.Threading.Thread.Sleep(20);
            client.HasCachedSnapshot.Should().BeFalse("an idle cached snapshot is released");
            hostDb.Checkpoint();
            var log = FileHelper.GetLogFile(file.Filename);
            (File.Exists(log) ? new FileInfo(log).Length : 0).Should().Be(0, "no lease remains, so the WAL is checkpointed away");
        }

        [Fact]
        public void A_crashed_coordinator_is_replaced_and_acknowledged_writes_survive()
        {
            using var file = new TempFile();
            using var first = new CoordinatedEngine(file.Filename);
            using var second = new CoordinatedEngine(file.Filename);
            using var firstDb = new LiteDatabase(first, disposeOnClose: false);
            using var secondDb = new LiteDatabase(second, disposeOnClose: false);
            firstDb.BeginTrans();
            firstDb.GetCollection("pending").Insert(new BsonDocument { ["_id"] = "uncommitted" });
            var docs = secondDb.GetCollection("docs");
            for (var i = 0; i < 50; i++) docs.Insert(new BsonDocument { ["_id"] = i });

            first.CrashCoordinator();
            var acknowledged = Enumerable.Range(0, 50).ToList();
            var unknown = new List<int>();
            for (var i = 50; i < 60; i++)
            {
                try
                {
                    docs.Insert(new BsonDocument { ["_id"] = i });
                    acknowledged.Add(i);
                }
                catch (LiteException ex) when (ex.Message.Contains("outcome is unknown"))
                {
                    unknown.Add(i);
                }
            }
            unknown.Should().HaveCountLessOrEqualTo(1, "only the call in flight when the pipe broke is ambiguous");
            second.IsCoordinator.Should().BeTrue("the surviving client took over");

            Action continueTransaction = () => firstDb.GetCollection("pending").Insert(new BsonDocument { ["_id"] = "late" });
            continueTransaction.Should().Throw<LiteException>().WithMessage("*transaction was aborted*");
            var ids = firstDb.GetCollection("docs").FindAll().Select(x => x["_id"].AsInt32).ToList();
            ids.Should().Contain(acknowledged);
            ids.Except(acknowledged).Should().BeSubsetOf(unknown);
            (secondDb.GetCollection("pending").FindById("uncommitted") == null).Should().BeTrue();
        }

        [Fact]
        public void A_snapshot_grant_waits_for_running_calls_and_holds_back_new_ones()
        {
            var gate = new LiteDB.Client.Coordinated.CoordinatorGate();
            gate.Enter();
            gate.TryClose(TimeSpan.FromMilliseconds(50)).Should().BeFalse("a call is still running");
            gate.Exit();
            gate.TryClose(TimeSpan.FromMilliseconds(50)).Should().BeTrue();
            var entered = new System.Threading.ManualResetEventSlim();
            var caller = new System.Threading.Thread(() =>
            {
                gate.Enter();
                entered.Set();
                gate.Exit();
            });
            caller.Start();
            entered.Wait(TimeSpan.FromMilliseconds(200)).Should().BeFalse("new calls wait while the client opens its snapshot");
            gate.Open();
            entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            caller.Join();
        }

        [Fact]
        public void A_busy_coordinator_does_not_block_direct_reads()
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var hostDb = new LiteDatabase(host, disposeOnClose: false);
            using var clientDb = new LiteDatabase(client, disposeOnClose: false);
            hostDb.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["v"] = "committed" });

            // A write that stays inside its engine call keeps the coordinator busy.
            var started = new System.Threading.ManualResetEventSlim();
            var release = new System.Threading.ManualResetEventSlim();
            IEnumerable<BsonDocument> Slow()
            {
                yield return new BsonDocument { ["_id"] = 1 };
                started.Set();
                release.Wait();
            }
            var writer = System.Threading.Tasks.Task.Run(() => hostDb.GetCollection("other").Insert(Slow()));
            started.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

            // The status page shows no structural change, so the snapshot opens without
            // the coordinator; the uncommitted write stays invisible.
            var (ipc, direct) = (client.IpcReads, client.DirectReads);
            clientDb.GetCollection("docs").FindById(1)["v"].AsString.Should().Be("committed");
            client.DirectReads.Should().Be(direct + 1);
            client.IpcReads.Should().Be(ipc);
            clientDb.GetCollection("other").Count().Should().Be(0);
            release.Set();
            writer.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            clientDb.GetCollection("other").Count().Should().Be(1);
        }

        [Fact]
        public void Coordinated_results_match_a_direct_mode_oracle()
        {
            using var file = new TempFile();
            var expected = new Dictionary<int, int>();
            var random = new Random(3006);
            using (var host = new CoordinatedEngine(file.Filename))
            using (var a = new CoordinatedEngine(file.Filename))
            using (var b = new CoordinatedEngine(file.Filename))
            {
                var databases = new[] { host, a, b }.Select(x => new LiteDatabase(x, disposeOnClose: false)).ToArray();
                databases[0].GetCollection("docs").EnsureIndex("value", "$.value");
                for (var step = 0; step < 400; step++)
                {
                    var db = databases[random.Next(databases.Length)].GetCollection("docs");
                    var id = random.Next(60);
                    var value = random.Next(1000);
                    switch (random.Next(4))
                    {
                        case 0:
                            db.Upsert(new BsonDocument { ["_id"] = id, ["value"] = value });
                            expected[id] = value;
                            break;
                        case 1:
                            db.Delete(id).Should().Be(expected.Remove(id));
                            break;
                        case 2:
                            var found = db.FindById(id);
                            if (expected.TryGetValue(id, out var stored)) found["value"].AsInt32.Should().Be(stored);
                            else (found == null).Should().BeTrue();
                            break;
                        default:
                            db.Count(Query.GT("value", 500)).Should().Be(expected.Values.Count(x => x > 500));
                            break;
                    }
                }
                foreach (var database in databases) database.Dispose();
                (a.DirectReads + b.DirectReads).Should().BeGreaterThan(0);
            }

            using var oracle = new LiteDatabase(file.Filename);
            oracle.GetCollection("docs").FindAll().ToDictionary(x => x["_id"].AsInt32, x => x["value"].AsInt32)
                .Should().Equal(expected);
        }
    }
}
#endif
