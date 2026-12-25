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
    }
}
#endif
