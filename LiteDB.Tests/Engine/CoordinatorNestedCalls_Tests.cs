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
    /// <summary>What a client's document source does or throws concerns its own operation, not the coordinator's engine.</summary>
    [Collection(CoordinatorPlatform_Tests.Collection)]
    public class CoordinatorNestedCalls_Tests
    {
        private sealed class Pair : IDisposable
        {
            private readonly TempFile _file = new TempFile();
            private readonly CoordinatedEngine _host;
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
            var next = old.Reverse().ToArray();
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
    }
}
#endif
