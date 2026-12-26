using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// OpenWrite must not run a registered file serializer again when it publishes the record (#3271).
    /// </summary>
    public class Issue3271_Tests
    {
        private const int Limit = 256;

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Registered_file_serializer_runs_once_when_preflight_serializes(bool large)
        {
            var calls = 0;
            var mapper = IncrementingMapper(() => calls++);
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename, mapper))
            {
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1, ["keep"] = true });
                db.FileStorage.Upload("file", "old.bin", new MemoryStream(new byte[] { 1, 2, 3 }), Metadata(large, 0));
                calls.Should().Be(1);
                db.FileStorage.FindById("file").Metadata["count"].AsInt32.Should().Be(1);

                using (var stream = db.FileStorage.OpenWrite("file", "new.bin", Metadata(large, 5)))
                {
                    stream.WriteByte(7);
                    stream.Flush();
                    stream.WriteByte(8);
                }

                calls.Should().Be(2);
                var stored = db.FileStorage.FindById("file");
                stored.Filename.Should().Be("new.bin");
                stored.Length.Should().Be(2);
                stored.Metadata["count"].AsInt32.Should().Be(6);
                Download(db, "file").Should().Equal(7, 8);
                db.GetCollection("rows").FindById(1)["keep"].AsBoolean.Should().BeTrue();
                db.Checkpoint();
            }

            using (var db = new LiteDatabase(file.Filename, mapper))
            {
                var stored = db.FileStorage.FindById("file");
                stored.Filename.Should().Be("new.bin");
                stored.Length.Should().Be(2);
                stored.Metadata["count"].AsInt32.Should().Be(6);
                Download(db, "file").Should().Equal(7, 8);
                db.GetCollection("rows").FindById(1)["keep"].AsBoolean.Should().BeTrue();
            }
        }

        [Fact]
        public void Mutating_serializer_replace_succeeds_when_the_first_record_fits()
        {
            var calls = 0;
            var ordinary = new BsonMapper();
            var mapper = new BsonMapper();
            mapper.RegisterType<LiteFileInfo<string>>(file =>
            {
                calls++;
                file.Metadata = new BsonDocument { ["wrapped"] = file.Metadata };
                var record = ordinary.ToDocument(file);
                return record;
            }, value =>
            {
                var record = new BsonDocument(value.AsDocument.GetElements().ToDictionary(x => x.Key, x => x.Value));
                var metadata = record["metadata"].AsDocument;
                while (metadata.ContainsKey("wrapped") && metadata.Count == 1) metadata = metadata["wrapped"].AsDocument;
                record["metadata"] = metadata;
                return ordinary.ToObject<LiteFileInfo<string>>(record);
            });

            using var file = new TempFile();
            var original = Enumerable.Range(0, 600_000).Select(x => (byte)x).ToArray();
            using (var db = new LiteDatabase(file.Filename, mapper))
            {
                db.FileStorage.Upload("file", "old.bin", new MemoryStream(original), NestedDocuments.Create(1, Limit - 2));
                calls.Should().Be(1);

                using (var stream = db.FileStorage.OpenWrite("file", "new.bin", NestedDocuments.Create(1, Limit - 2)))
                {
                    stream.Write(new byte[] { 9, 9, 9 }, 0, 3);
                }

                calls.Should().Be(2);
                db.FileStorage.FindById("file").Filename.Should().Be("new.bin");
                Download(db, "file").Should().Equal(9, 9, 9);
                db.Checkpoint();
            }

            using (var db = new LiteDatabase(file.Filename, mapper))
            {
                db.FileStorage.FindById("file").Filename.Should().Be("new.bin");
                Download(db, "file").Should().Equal(9, 9, 9);
            }
        }

        [Fact]
        public void Mapped_length_field_is_kept_when_the_preflight_record_is_reused()
        {
            var mapper = new BsonMapper();
            mapper.Entity<LiteFileInfo<string>>().Field(x => x.Length, "size");
            using var db = new LiteDatabase(new MemoryStream(), mapper);
            var metadata = NestedDocuments.Create(1, 40);

            db.FileStorage.Upload("file", "a.bin", new MemoryStream(new byte[] { 1 }), metadata);
            using (var stream = db.FileStorage.OpenWrite("file", "b.bin", metadata)) stream.Write(new byte[] { 2, 3 }, 0, 2);

            var stored = db.FileStorage.FindById("file");
            stored.Filename.Should().Be("b.bin");
            stored.Length.Should().Be(2);
            Download(db, "file").Should().Equal(2, 3);
            db.GetCollection("_files").FindById("file")["size"].AsInt64.Should().Be(2);
        }

        [Fact]
        public void First_serialize_refusal_still_keeps_the_stored_file()
        {
            using var db = new LiteDatabase(new MemoryStream());
            var original = new byte[] { 1, 2, 3 };
            db.FileStorage.Upload("file", "old.bin", new MemoryStream(original));

            Action open = () => db.FileStorage.OpenWrite("file", "new.bin", NestedDocuments.Create(1, Limit));
            open.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);

            db.FileStorage.FindById("file").Filename.Should().Be("old.bin");
            Download(db, "file").Should().Equal(original);
        }

        private static BsonMapper IncrementingMapper(Action onSerialize)
        {
            var ordinary = new BsonMapper();
            var mapper = new BsonMapper();
            mapper.RegisterType<LiteFileInfo<string>>(file =>
            {
                onSerialize();
                var record = ordinary.ToDocument(file);
                record["metadata"]["count"] = record["metadata"]["count"].AsInt32 + 1;
                return record;
            }, value => ordinary.ToObject<LiteFileInfo<string>>(value.AsDocument));
            return mapper;
        }

        private static BsonDocument Metadata(bool large, int count)
        {
            if (!large)
            {
                var deep = NestedDocuments.Create(1, 40);
                deep["count"] = count;
                return deep;
            }

            return new BsonDocument
            {
                ["count"] = count,
                ["pad"] = new byte[ushort.MaxValue * 4]
            };
        }

        private static byte[] Download(LiteDatabase db, string id)
        {
            var content = new MemoryStream();
            db.FileStorage.Download(id, content);
            return content.ToArray();
        }
    }
}
