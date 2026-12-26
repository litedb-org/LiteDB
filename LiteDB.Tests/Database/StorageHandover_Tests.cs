using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Database
{
    /// <summary>The caller's code stores or opens the same file, or changes its record, while a writer publishes it.</summary>
    public class StorageHandover_Tests
    {
        private static byte[] Read(ILiteDatabase db)
        {
            var read = new MemoryStream();
            db.FileStorage.Download("file", read);
            return read.ToArray();
        }

        private static LiteDatabase Open(Func<string, BsonValue, BsonValue> transform, out LiteEngine engine)
        {
            engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), ReadTransform = transform });
            return new LiteDatabase(engine, disposeOnClose: false);
        }

        [Theory]
        [InlineData(true, true, true)]
        [InlineData(true, true, false)]
        [InlineData(true, false, true)]
        [InlineData(true, false, false)]
        [InlineData(false, true, true)]
        [InlineData(false, true, false)]
        [InlineData(false, false, true)]
        [InlineData(false, false, false)]
        public void A_writer_that_a_serializer_has_superseded_stores_nothing(bool upload, bool existing, bool transaction)
        {
            LiteDatabase db = null;
            var nested = false;
            var ordinary = new BsonMapper();
            var mapper = new BsonMapper();
            mapper.RegisterType<LiteFileInfo<string>>(
                info =>
                {
                    if (nested)
                    {
                        nested = false;
                        db.FileStorage.Upload("file", "nested", new MemoryStream(new byte[] { 3 }));
                    }
                    return ordinary.ToDocument(info);
                },
                value => ordinary.ToObject<LiteFileInfo<string>>(value.AsDocument));
            using (db = new LiteDatabase(":memory:", mapper))
            {
                if (existing) db.FileStorage.Upload("file", "old", new MemoryStream(new byte[] { 1 }));
                if (transaction) db.BeginTrans();
                Action store = () =>
                {
                    if (upload)
                    {
                        nested = true;
                        db.FileStorage.Upload("file", "outer", new MemoryStream(new byte[] { 2 }));
                        return;
                    }
                    var writer = db.FileStorage.OpenWrite("file", "outer");
                    writer.WriteByte(2);
                    nested = true;
                    writer.Dispose();
                };
                store.Should().Throw<LiteException>().Which.Message.Should().Contain("not replaced");
                if (transaction) db.Commit().Should().BeTrue();

                // The nested upload belongs to the transaction: that of the caller stays, that of the writer is undone.
                if (transaction) Read(db).Should().Equal(3);
                else if (existing) Read(db).Should().Equal(1);
                else db.FileStorage.Exists("file").Should().BeFalse();
            }
        }

        [Fact]
        public void A_writer_that_was_opened_while_the_last_one_ended_keeps_its_marker()
        {
            ILiteDatabase db = null;
            Stream next = null;
            var armed = false;
            db = Open((collection, value) =>
            {
                if (!armed || collection != "_files" || value["filename"] != "first") return value;
                armed = false;
                next = db.FileStorage.OpenWrite("file", "next");
                return value;
            }, out var engine);
            using (engine)
            using (db)
            {
                db.FileStorage.Upload("file", "old", new MemoryStream(new byte[] { 1 }));
                var first = db.FileStorage.OpenWrite("file", "first");
                first.WriteByte(2);
                armed = true;
                first.Dispose();
                next.Should().NotBeNull();
                Read(db).Should().Equal(2);

                next.WriteByte(3);
                next.Dispose();
                Read(db).Should().Equal(3);
                db.GetCollection("_chunks").Count().Should().Be(1);
            }
        }

        [Fact]
        public void A_transform_that_changes_the_id_of_a_record_does_not_move_the_file()
        {
            var change = false;
            using var db = Open((collection, value) =>
            {
                if (change && collection == "_files") value["_id"] = "other";
                return value;
            }, out var engine);
            using (engine)
            {
                db.FileStorage.Upload("file", "old", new MemoryStream(new byte[] { 1 }));
                change = true;
                db.FileStorage.Upload("file", "new", new MemoryStream(new byte[] { 2, 2 }));
                change = false;
                db.GetCollection("_files").FindAll().Single()["_id"].AsString.Should().Be("file");
                Read(db).Should().Equal(2, 2);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_writer_goes_on_after_the_read_of_its_record_failed(bool changed)
        {
            var fail = false;
            using var db = Open((collection, value) =>
            {
                if (collection != "_files" || value["uploadDate"].IsNull) return value;
                if (fail) throw new IOException("of the caller");
                value["uploadDate"] = value["uploadDate"].AsDateTime.Date;
                return value;
            }, out var engine);
            using (engine)
            {
                var writer = db.FileStorage.OpenWrite("file", "new");
                writer.WriteByte(1);
                fail = true;
                writer.Flush();
                fail = false;
                if (changed) db.FileStorage.Upload("file", "other", new MemoryStream(new byte[] { 9 }));
                writer.WriteByte(2);
                Action dispose = () => writer.Dispose();
                if (changed) dispose.Should().Throw<LiteException>().Which.Message.Should().Contain("not replaced");
                else dispose.Should().NotThrow();
                Read(db).Should().Equal(changed ? new byte[] { 9 } : new byte[] { 1, 2 });
            }
        }
    }
}
