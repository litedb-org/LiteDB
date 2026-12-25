using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Database
{
    /// <summary>
    /// File storage that is used by the document source of a write: it works on what that write has stored.
    /// </summary>
    public class StorageInSource_Tests
    {
        private const int Length = 2 * LiteFileStream<string>.MAX_CHUNK_SIZE + 5;

        private static byte[] Bytes(int seed) => Enumerable.Range(0, Length).Select(i => (byte)(i * 31 + i / 251 + seed)).ToArray();

        private static BsonDocument Doc(int id) => new BsonDocument { ["_id"] = id };

        private static byte[] Read(ILiteDatabase db)
        {
            var read = new MemoryStream();
            db.FileStorage.Download("file", read);
            return read.ToArray();
        }

        private static void Write(ILiteDatabase db, byte[] content, BsonDocument metadata, bool flush)
        {
            using var writer = db.FileStorage.OpenWrite("file", "new.bin", metadata);
            writer.Write(content, 0, 10);
            if (flush) writer.Flush();
            writer.Write(content, 10, content.Length - 10);
        }

        public static IEnumerable<object[]> Cases() =>
            from shared in new[] { false, true }
            from transform in new[] { false, true }
            from existing in new[] { false, true }
            from metadata in new[] { 10, 100_000 }
            from how in new[] { "upload", "write", "flush" }
            select new object[] { shared, transform, existing, metadata, how };

        [Theory]
        [MemberData(nameof(Cases))]
        public void A_source_can_store_change_and_delete_a_file(bool shared, bool transform, bool existing, int metadata, string how)
        {
            using var file = new TempFile();
            var settings = new EngineSettings { Filename = file.Filename };
            if (transform) settings.ReadTransform = (collection, value) => value;
            using ILiteEngine engine = shared ? new SharedEngine(settings) : new LiteEngine(settings);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            BsonDocument meta(string text) => new BsonDocument { ["text"] = text, ["pad"] = new byte[metadata] };
            if (existing) db.FileStorage.Upload("file", "old.bin", new MemoryStream(new byte[300]), meta("old"));
            db.FileStorage.Upload("gone", "old.bin", new MemoryStream(new byte[300]));

            IEnumerable<BsonDocument> source()
            {
                yield return Doc(1);
                if (how == "upload") db.FileStorage.Upload("file", "new.bin", new MemoryStream(Bytes(1)), meta("new"));
                else Write(db, Bytes(1), meta("new"), how == "flush");
                db.FileStorage.Exists("file").Should().BeTrue();
                Read(db).Should().Equal(Bytes(1));
                db.FileStorage.SetMetadata("file", meta("changed")).Should().BeTrue();
                db.FileStorage.FindById("file").Metadata["text"].AsString.Should().Be("changed");
                db.FileStorage.Delete("gone").Should().BeTrue();
                db.FileStorage.Exists("gone").Should().BeFalse();
                yield return Doc(2);
            }
            db.GetCollection("docs").Insert(source()).Should().Be(2);

            Read(db).Should().Equal(Bytes(1));
            db.FileStorage.FindById("file").Metadata["text"].AsString.Should().Be("changed");
            db.GetCollection("_chunks").Count().Should().Be(3);
        }
    }
}
