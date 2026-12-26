using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Metadata of a file that cannot be stored is refused before the old content is deleted.
    /// </summary>
    public class Issue3193_FileStorage_Tests
    {
        // The file record is written after the content. It was refused only then, with the old content gone.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Refused_file_record_keeps_the_stored_file(bool vector)
        {
            using var db = new LiteDatabase(new MemoryStream());
            var content = Enumerable.Range(0, 600_000).Select(x => (byte)x).ToArray();
            db.FileStorage.Upload("file", "old.bin", new MemoryStream(content));
            var metadata = new BsonDocument { ["v"] = vector ? OversizedVector() : new byte[Constants.MAX_DOCUMENT_SIZE - 50] };

            foreach (var write in new Action[]
            {
                () => db.FileStorage.OpenWrite("file", "new.bin", metadata),
                () => db.FileStorage.Upload("file", "new.bin", new MemoryStream(new byte[10]), metadata),
                () => db.FileStorage.SetMetadata("file", metadata)
            })
            {
                write.Should().Throw<LiteException>().WithMessage(vector ? "Vector has*" : "Document size exceed*");
            }

            var read = new MemoryStream();
            db.FileStorage.Download("file", read).Filename.Should().Be("old.bin");
            read.ToArray().Should().Equal(content);

            metadata["v"] = new byte[Constants.MAX_DOCUMENT_SIZE - 300];
            using (var stream = db.FileStorage.OpenWrite("file", "new.bin", metadata)) stream.WriteByte(7);
            db.FileStorage.FindById("file").Metadata["v"].AsBinary.Length.Should().Be(Constants.MAX_DOCUMENT_SIZE - 300);
        }

        [Fact]
        public void Refused_file_name_keeps_the_stored_file()
        {
            using var db = new LiteDatabase(new MemoryStream());
            db.FileStorage.Upload("file", "old.bin", new MemoryStream(new byte[] { 1, 2, 3 }));

            Action write = () => db.FileStorage.OpenWrite("file", new string('a', Constants.MAX_DOCUMENT_SIZE)).Dispose();
            write.Should().Throw<LiteException>().WithMessage("Document size exceed*");

            var read = new MemoryStream();
            db.FileStorage.Download("file", read).Filename.Should().Be("old.bin");
            read.ToArray().Should().Equal(1, 2, 3);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Refused_file_record_leaves_the_transaction_open(bool vector)
        {
            using var db = new LiteDatabase(new MemoryStream());
            var metadata = new BsonDocument { ["v"] = vector ? OversizedVector() : new byte[Constants.MAX_DOCUMENT_SIZE] };
            db.BeginTrans().Should().BeTrue();
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });

            Action open = () => db.FileStorage.OpenWrite("file", "a.bin", metadata);
            Action upload = () => db.FileStorage.Upload("file", "a.bin", new MemoryStream(new byte[10]), metadata);
            open.Should().Throw<LiteException>();
            upload.Should().Throw<LiteException>();

            db.Commit().Should().BeTrue();
            db.GetCollection("rows").Count().Should().Be(1);
            db.FileStorage.FindAll().Should().BeEmpty();
        }

        [Fact]
        public void Found_file_can_be_replaced()
        {
            using var db = new LiteDatabase(new MemoryStream());
            db.FileStorage.Upload("file", "a.bin", new MemoryStream(new byte[] { 1 }));

            using (var stream = db.FileStorage.FindAll().Single().OpenWrite()) stream.WriteByte(7);

            var read = new MemoryStream();
            db.FileStorage.Download("file", read);
            read.ToArray().Should().Equal(7);
        }

        // The record is what the mapper of the database makes of the file.
        [Fact]
        public void File_record_is_checked_as_the_mapper_stores_it()
        {
            var mapper = new BsonMapper();
            mapper.Entity<LiteFileInfo<string>>().Ignore(x => x.Metadata);
            using var db = new LiteDatabase(new MemoryStream(), mapper);

            db.FileStorage.Upload("file", "a.bin", new MemoryStream(new byte[] { 1 }), new BsonDocument { ["b"] = new byte[20_000_000] });

            db.FileStorage.Exists("file").Should().BeTrue();
        }

        private static BsonValue OversizedVector() => new BsonArray { new BsonVector(new float[ushort.MaxValue + 1]) };
    }
}
