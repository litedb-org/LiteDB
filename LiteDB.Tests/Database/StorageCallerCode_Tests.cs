using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Database
{
    /// <summary>The mapper and the ReadTransform run code of the caller while a file is replaced.</summary>
    public class StorageCallerCode_Tests
    {
        private const int Chunk = LiteFileStream<string>.MAX_CHUNK_SIZE;

        private static byte[] Bytes(int length, int seed) => Enumerable.Range(0, length).Select(i => (byte)(i * 31 + i / 251 + seed)).ToArray();

        private static byte[] Read(ILiteDatabase db)
        {
            var read = new MemoryStream();
            db.FileStorage.Download("file", read);
            return read.ToArray();
        }

        [Theory]
        [InlineData(true, true, 10)]
        [InlineData(true, true, Chunk)]
        [InlineData(true, true, 2 * Chunk + 5)]
        [InlineData(true, false, 10)]
        [InlineData(true, false, Chunk)]
        [InlineData(false, true, 10)]
        [InlineData(false, true, Chunk)]
        [InlineData(false, false, 10)]
        [InlineData(false, false, 2 * Chunk + 5)]
        public void A_serializer_that_ends_the_transaction_changes_nothing(bool upload, bool existing, int length)
        {
            LiteDatabase db = null;
            var end = false;
            var ordinary = new BsonMapper();
            var mapper = new BsonMapper();
            mapper.RegisterType<LiteFileInfo<string>>(
                info =>
                {
                    if (end) db.Rollback().Should().BeTrue();
                    return ordinary.ToDocument(info);
                },
                value => ordinary.ToObject<LiteFileInfo<string>>(value.AsDocument));
            using var file = new TempFile();
            var old = Bytes(1, 1);
            var content = Bytes(length, 2);
            using (db = new LiteDatabase(file.Filename, mapper))
            {
                if (existing) db.FileStorage.Upload("file", "old", new MemoryStream(old));
                Action store = () =>
                {
                    if (upload)
                    {
                        end = true;
                        db.FileStorage.Upload("file", "new", new MemoryStream(content));
                        return;
                    }
                    var writer = db.FileStorage.OpenWrite("file", "new");
                    writer.Write(content, 0, length);
                    end = true;
                    writer.Dispose();
                };
                store.Should().Throw<LiteException>().WithMessage("*was not stored*");
                end = false;
                Verify(db);

                db.FileStorage.Upload("file", "next", new MemoryStream(content));
                Read(db).Should().Equal(content);
                db.FileStorage.Delete("file").Should().BeTrue();
                db.GetCollection("_chunks").Count().Should().Be(0);
            }

            void Verify(ILiteDatabase current)
            {
                current.FileStorage.Exists("file").Should().Be(existing);
                if (existing) Read(current).Should().Equal(old);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_replacement_that_failed_after_its_writes_cannot_be_committed(bool existing)
        {
            var fail = false;
            using var file = new TempFile();
            var settings = new EngineSettings
            {
                Filename = file.Filename,
                ReadTransform = (collection, value) =>
                    fail && collection == "_files" && value["filename"] == "new" ? throw new IOException("of the caller") : value
            };
            var old = Bytes(Chunk + 1, 1);
            using (var engine = new LiteEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                if (existing) db.FileStorage.Upload("file", "old", new MemoryStream(old));
                db.BeginTrans();
                var writer = db.FileStorage.OpenWrite("file", "new");
                writer.Write(new byte[10], 0, 10);
                fail = true;
                Action dispose = () => writer.Dispose();
                dispose.Should().Throw<IOException>();
                fail = false;
                db.Commit().Should().BeFalse("the transaction holds a file that was reported as not stored");
                db.FileStorage.Exists("file").Should().Be(existing);
                if (existing) Read(db).Should().Equal(old);
            }

            using var reopened = new LiteDatabase(file.Filename);
            reopened.FileStorage.Exists("file").Should().Be(existing);
            if (existing) Read(reopened).Should().Equal(old);
        }
    }
}
