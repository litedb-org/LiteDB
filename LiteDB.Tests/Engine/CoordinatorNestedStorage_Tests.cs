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

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Reads_of_a_client_use_its_own_read_transform_wherever_they_run(bool transaction)
        {
            using var file = new TempFile();
            EngineSettings settings(string mark) => new EngineSettings
            {
                Filename = file.Filename,
                ReadTransform = (collection, value) => new BsonDocument { ["_id"] = value["_id"], ["by"] = value["by"].AsString + mark }
            };
            using var host = new CoordinatedEngine(settings("host"));
            using var client = new CoordinatedEngine(settings("client"));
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
            seen.Should().Equal("client", "client", "client");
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
