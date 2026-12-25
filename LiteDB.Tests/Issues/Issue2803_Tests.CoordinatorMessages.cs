#if !NETFRAMEWORK
#pragma warning disable LITEDB_EXPERIMENTAL_COORDINATOR
using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>What a client of the coordinator can send, and what it saves with a failed statement.</summary>
    public partial class Issue2803Coordinator_Tests
    {
        private sealed class FailingIds : IEnumerable<BsonValue>, IEnumerator<BsonValue>
        {
            internal readonly Exception First = new FormatException("injected failure of the ids");
            internal readonly Exception End = new InvalidOperationException("injected failure of their end");
            public BsonValue Current => null;
            object System.Collections.IEnumerator.Current => null;
            public IEnumerator<BsonValue> GetEnumerator() => this;
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this;
            public bool MoveNext() => throw First;
            public void Reset() => throw new NotSupportedException();
            public void Dispose() => throw End;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Failed_end_of_the_ids_does_not_hide_why_they_failed(bool throughClient)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            host.Pragma("USER_VERSION");
            var ids = new FailingIds();

            Record.Exception(() => (throughClient ? client : host).Delete("rows", ids)).Should().BeSameAs(ids.First);

            ids.First.Data["LiteDB.InputRelease"].Should().BeSameAs(ids.End);
            Record.Exception(() => (throughClient ? client : host).Delete("rows", null)).Should().BeOfType<ArgumentNullException>();
        }

        /// <summary>What the end of the documents of a failed statement writes is not saved, as with a local engine.</summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void End_of_the_documents_of_a_failed_statement_saves_nothing(bool throughClient, bool nested)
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

            IEnumerable<BsonDocument> Outer()
            {
                engine.Insert("rows", Input(1), BsonAutoId.Int32);
                yield break;
            }

            var failure = Record.Exception(() => engine.Insert(nested ? "outer" : "rows", nested ? Outer() : Input(1), BsonAutoId.Int32));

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

            // A document that the coordinator could not read is not sent, and the transaction goes on.
            client.BeginTrans().Should().BeTrue();
            client.Insert("rows", new[] { new BsonDocument { ["_id"] = 3 } }, BsonAutoId.Int32);
            Record.Exception(() => client.Delete("rows", new BsonValue[] { Nested(1, 300) })).Should().BeOfType<LiteException>()
                .Which.Message.Should().Contain("levels deep");
            client.Commit().Should().BeTrue();

            host.Pragma("USER_VERSION").AsInt32.Should().Be(0);
            using var db = new LiteDatabase(client, disposeOnClose: false);
            db.GetCollection("rows").Count().Should().Be(3);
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
    }
}
#endif
