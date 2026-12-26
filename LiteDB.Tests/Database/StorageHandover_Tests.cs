using System;
using System.IO;
using System.Linq;
using System.Threading;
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

        [Theory]
        [InlineData("empty", true)]
        [InlineData("empty", false)]
        [InlineData("delete", true)]
        [InlineData("large", false)]
        public void A_small_upload_notices_every_change_of_the_file_by_its_serializer(string action, bool existing)
        {
            LiteDatabase db = null;
            var armed = false;
            var ordinary = new BsonMapper();
            var mapper = new BsonMapper();
            mapper.RegisterType<LiteFileInfo<string>>(
                info =>
                {
                    if (armed)
                    {
                        armed = false;
                        if (action == "delete") db.FileStorage.Delete("file").Should().BeTrue();
                        else db.FileStorage.Upload("file", action, new MemoryStream(new byte[action == "empty" ? 0 : 300_000]));
                    }
                    return ordinary.ToDocument(info);
                },
                value => ordinary.ToObject<LiteFileInfo<string>>(value.AsDocument));
            using (db = new LiteDatabase(":memory:", mapper))
            {
                if (existing) db.FileStorage.Upload("file", "old", new MemoryStream(new byte[] { 1 }));
                armed = true;
                Action store = () => db.FileStorage.Upload("file", "outer", new MemoryStream(new byte[] { 2 }));
                store.Should().Throw<LiteException>().Which.Message.Should().Contain("not replaced");
                db.FileStorage.Exists("file").Should().Be(existing);
                if (existing) Read(db).Should().Equal(1);
                store();
                Read(db).Should().Equal(2);
            }
        }

        [Fact]
        public void A_rollback_is_noticed_after_a_failed_read_when_the_record_has_other_field_names()
        {
            var fail = false;
            var mapper = new BsonMapper();
            mapper.RegisterType<LiteFileInfo<string>>(
                info => new BsonDocument { ["name"] = info.Filename, ["date"] = info.UploadDate, ["size"] = info.Length, ["parts"] = info.Chunks },
                value => fail && value["name"] == "new" ? throw new IOException("of the caller") : new BsonMapper().ToObject<LiteFileInfo<string>>(new BsonDocument
                {
                    ["_id"] = value["_id"], ["filename"] = value["name"], ["mimeType"] = "x", ["uploadDate"] = value["date"],
                    ["length"] = value["size"], ["chunks"] = value["parts"], ["metadata"] = new BsonDocument()
                }));
            using var db = new LiteDatabase(":memory:", mapper);
            db.FileStorage.Upload("file", "old", new MemoryStream(new byte[] { 1 }));
            var writer = db.FileStorage.OpenWrite("file", "new");
            db.BeginTrans().Should().BeTrue();
            writer.WriteByte(2);
            fail = true;
            writer.Flush();
            fail = false;
            db.Rollback().Should().BeTrue();
            writer.WriteByte(3);
            Action dispose = () => writer.Dispose();
            dispose.Should().Throw<LiteException>().Which.Message.Should().Contain("not replaced");
            Read(db).Should().Equal(1);
        }

        [Fact]
        public void A_chunk_after_a_failed_read_does_not_wait_for_the_files()
        {
            var fail = false;
            using var db = Open((collection, value) => fail && collection == "_files" ? throw new IOException("of the caller") : value, out var engine);
            using (engine)
            {
                db.Timeout = TimeSpan.FromSeconds(1);
                db.FileStorage.Upload("other", "other", new MemoryStream(new byte[] { 1 }));
                var writer = db.FileStorage.OpenWrite("file", "new");
                writer.WriteByte(1);
                fail = true;
                writer.Flush();
                fail = false;

                using var held = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                var thread = new Thread(() =>
                {
                    db.BeginTrans();
                    db.FileStorage.SetMetadata("other", new BsonDocument { ["a"] = 1 });
                    held.Set();
                    release.Wait(TimeSpan.FromSeconds(30));
                    db.Commit();
                });
                thread.Start();
                held.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                try { writer.Write(new byte[300_000], 0, 300_000); }
                finally
                {
                    release.Set();
                    thread.Join();
                }
                writer.Dispose();
                Read(db).Length.Should().Be(300_001);
            }
        }

        [Fact]
        public void Metadata_that_changes_after_a_failed_read_does_not_stop_the_writer()
        {
            var fail = false;
            using var db = Open((collection, value) =>
            {
                if (collection != "_files" || value["filename"].IsNull) return value;
                if (fail) throw new IOException("of the caller");
                value["filename"] = value["filename"].AsString.ToUpperInvariant();
                return value;
            }, out var engine);
            using (engine)
            {
                var writer = db.FileStorage.OpenWrite("file", "new");
                writer.WriteByte(1);
                fail = true;
                writer.Flush();
                // Adding a chunk needs no record.
                writer.Write(new byte[300_000], 0, 300_000);
                fail = false;
                db.FileStorage.SetMetadata("file", new BsonDocument { ["a"] = 1 }).Should().BeTrue();
                writer.Dispose();
                Read(db).Length.Should().Be(300_001);
            }
        }

        [Theory]
        [InlineData(1, false)]
        [InlineData(1, true)]
        [InlineData(300_000, false)]
        public void An_upload_notices_an_empty_file_that_its_source_has_stored(int length, bool existing)
        {
            using var db = new LiteDatabase(":memory:");
            if (existing) db.FileStorage.Upload("file", "old", new MemoryStream(new byte[] { 1 }));
            Action store = () => db.FileStorage.Upload("file", "outer", new NestedUpload(db, new byte[length]));
            store.Should().Throw<LiteException>().Which.Message.Should().Contain("not replaced");
            db.FileStorage.Exists("file").Should().Be(existing);
        }

        [Fact]
        public void A_rollback_is_noticed_when_the_mapper_shows_dates_by_day()
        {
            var fail = false;
            var ordinary = new BsonMapper();
            var mapper = new BsonMapper();
            mapper.RegisterType<LiteFileInfo<string>>(info => ordinary.ToDocument(info), value =>
            {
                if (fail && value["filename"] == "new") throw new IOException("of the caller");
                var shown = new BsonDocument();
                value.AsDocument.CopyTo(shown);
                shown["uploadDate"] = value["uploadDate"].AsDateTime.Date;
                return ordinary.ToObject<LiteFileInfo<string>>(shown);
            });
            foreach (var read in new[] { true, false })
            {
                using var db = new LiteDatabase(":memory:", mapper);
                db.FileStorage.Upload("file", "old", new MemoryStream(new byte[] { 1 }));
                var writer = db.FileStorage.OpenWrite("file", "new");
                db.BeginTrans().Should().BeTrue();
                writer.WriteByte(2);
                fail = !read;
                writer.Flush();
                fail = false;
                db.Rollback().Should().BeTrue();
                writer.WriteByte(3);
                Action dispose = () => writer.Dispose();
                dispose.Should().Throw<LiteException>().Which.Message.Should().Contain("not replaced");
                Read(db).Should().Equal(1);
            }
        }

        /// <summary>A callback for raw documents rolls back in each of its calls while a file is replaced, one at a time.</summary>
        [Fact]
        public void A_callback_for_raw_documents_cannot_end_the_transaction_between_two_writes()
        {
            const int length = 300_000;
            for (var call = 1; ; call++)
            {
                LiteDatabase db = null;
                var calls = 0;
                var armed = false;
                var mapper = new BsonMapper();
                mapper.OnDeserialization = (sender, type, value) =>
                {
                    if (!armed || ++calls != call) return value;
                    db.Rollback();
                    return value;
                };
                using (db = new LiteDatabase(":memory:", mapper))
                {
                    db.FileStorage.Upload("file", "old", new MemoryStream(new byte[] { 1 }));
                    var writer = db.FileStorage.OpenWrite("file", "new");
                    db.BeginTrans().Should().BeTrue();
                    armed = true;
                    var error = Record.Exception(() =>
                    {
                        writer.Write(new byte[length], 0, length);
                        writer.Dispose();
                    });
                    armed = false;
                    db.Commit();
                    Read(db).Length.Should().Be(error == null ? length : 1, "call {0} ended with {1}", call, error);
                }
                if (calls < call) break;
            }
        }

        [Fact]
        public void A_writer_whose_content_was_rolled_back_removes_its_marker()
        {
            using var db = new LiteDatabase(":memory:");
            db.FileStorage.Upload("file", "old", new MemoryStream(new byte[] { 1 }));
            var writer = db.FileStorage.OpenWrite("file", "new");
            db.BeginTrans().Should().BeTrue();
            writer.WriteByte(2);
            writer.Flush();
            db.Rollback().Should().BeTrue();
            writer.Dispose();
            Read(db).Should().Equal(1);
            db.GetCollection("_chunks").Count().Should().Be(1);
        }

        private class NestedUpload : MemoryStream
        {
            private readonly ILiteDatabase _db;
            private bool _done;

            public NestedUpload(ILiteDatabase db, byte[] content) : base(content) => _db = db;

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (!_done) _db.FileStorage.Upload("file", "nested", new MemoryStream());
                _done = true;
                return base.Read(buffer, offset, count);
            }
        }
    }
}
