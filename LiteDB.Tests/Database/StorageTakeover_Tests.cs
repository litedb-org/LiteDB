using System;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Database
{
    /// <summary>A rollback, another writer or a deletion at any point while a file is replaced.</summary>
    public class StorageTakeover_Tests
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

        [Fact]
        public void A_writer_that_does_not_know_the_marker_is_noticed_after_a_failed_read()
        {
            var fail = false;
            using var db = Open((collection, value) => fail && collection == "_files" ? throw new IOException("of the caller") : value, out var engine);
            using (engine)
            {
                var writer = db.FileStorage.OpenWrite("file", "new");
                writer.WriteByte(1);
                fail = true;
                writer.Flush();
                fail = false;
                // As an older version of LiteDB replaces a file.
                var record = db.GetCollection("_files").FindById("file");
                record["uploadDate"] = record["uploadDate"].AsDateTime.AddSeconds(1);
                record["length"] = 3L;
                db.GetCollection("_files").Update(record);
                db.GetCollection("_chunks").Update(new BsonDocument { ["_id"] = new BsonDocument { ["f"] = "file", ["n"] = 0 }, ["data"] = new byte[] { 7, 8, 9 } });
                writer.WriteByte(2);
                Action dispose = () => writer.Dispose();
                dispose.Should().Throw<LiteException>().Which.Message.Should().Contain("not replaced");
                Read(db).Should().Equal(7, 8, 9);
            }
        }

        [Fact]
        public void A_deletion_by_condition_runs_no_transform()
        {
            var armed = false;
            var calls = 0;
            using var db = Open((collection, value) =>
            {
                if (armed) calls++;
                return armed ? new BsonDocument { ["i"] = 3 } : value;
            }, out var engine);
            using (engine)
            {
                var rows = db.GetCollection("rows");
                rows.Insert(Enumerable.Range(1, 3).Select(i => new BsonDocument { ["_id"] = i }));
                armed = true;
                rows.DeleteMany("_id < 2").Should().Be(1);
                armed = false;
                calls.Should().Be(0);
                rows.FindAll().Select(x => x["_id"].AsInt32).Should().Equal(2, 3);
            }
        }

        [Theory]
        [InlineData("open")]
        [InlineData("upload")]
        [InlineData("delete")]
        public void A_transform_that_takes_the_file_over_in_any_call_leaves_a_whole_file(string action)
        {
            const int large = 700_000;
            for (var call = 1; ; call++)
            {
                ILiteDatabase db = null;
                Stream next = null;
                var calls = 0;
                var armed = false;
                db = Open((collection, value) =>
                {
                    if (!armed || ++calls != call) return value;
                    armed = false;
                    if (action == "open") next = db.FileStorage.OpenWrite("file", "next");
                    else if (action == "upload") db.FileStorage.Upload("file", "nested", new MemoryStream(new byte[large]));
                    else db.FileStorage.Delete("file");
                    return value;
                }, out var engine);
                using (engine)
                using (db)
                {
                    db.FileStorage.Upload("file", "old", new MemoryStream(new byte[large - 1]));
                    var writer = db.FileStorage.OpenWrite("file", "new");
                    armed = true;
                    var error = Record.Exception(() =>
                    {
                        writer.WriteByte(1);
                        writer.Flush();
                        writer.WriteByte(2);
                        writer.Dispose();
                    });
                    var ran = !armed;
                    armed = false;
                    if (next != null)
                    {
                        next.WriteByte(3);
                        // The transaction of a refused writer takes the opening of the next one with it.
                        var refused = Record.Exception(() => next.Dispose());
                        if (error == null) refused.Should().BeNull("call {0}", call);
                        if (refused == null) Read(db).Should().Equal(new byte[] { 3 }, "call {0}", call);
                    }
                    var chunks = 0;
                    if (db.FileStorage.Exists("file"))
                    {
                        var length = Read(db).Length;
                        new[] { 1, 2, large - 1, large }.Should().Contain(length, "call {0}", call);
                        chunks = length < 3 ? length : 3; // one for each flush
                    }
                    else action.Should().Be("delete");
                    db.GetCollection("_chunks").Count().Should().Be(chunks, "call {0} error {1} chunks {2}", call, error, string.Join("|", db.GetCollection("_chunks").FindAll().Select(x => x["_id"] + ":" + (x["data"].AsBinary?.Length ?? -1))));
                    if (!ran) break;
                }
            }
        }
    }
}
