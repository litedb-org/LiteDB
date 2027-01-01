using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>What a failed or competing write of a stored file leaves behind.</summary>
    public partial class Issue2803_Tests
    {
        /// <summary>Another writer comes while the old content is removed: it waits, and none of its file is lost.</summary>
        [Fact]
        public void Open_of_a_file_stream_leaves_the_record_of_another_writer()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            using var other = new LiteDatabase(engine, disposeOnClose: false);
            var forwarding = new DispatchForwardingEngine(engine);
            using var db = new LiteDatabase(forwarding, disposeOnClose: false);
            db.FileStorage.Upload("b", "old.bin", new MemoryStream(new byte[10]));
            Task upload = null;
            using var started = new ManualResetEventSlim();
            forwarding.BeforeUpdateMany = () =>
            {
                upload = Task.Run(() =>
                {
                    started.Set();
                    other.FileStorage.Upload("b", "other.bin", new MemoryStream(Content));
                });
                started.Wait(Bound).Should().BeTrue();
                upload.Wait(200).Should().BeFalse("the file is locked until its record says that it has no content");
            };

            using (var stream = db.FileStorage.OpenWrite("b", "mine.bin"))
            {
                upload.Wait(Bound).Should().BeTrue();
                Record.Exception(() => stream.Write(Content, 0, Content.Length))
                    .Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
            }

            using var download = new MemoryStream();
            other.FileStorage.Download("b", download).Filename.Should().Be("other.bin");
            download.ToArray().Should().Equal(Content);
        }

        /// <summary>A file info whose stream was rolled back describes the file no more: the stored record counts.</summary>
        [Fact]
        public void Failed_write_through_a_reused_file_info_leaves_no_mixed_file()
        {
            using var db = new LiteDatabase(new MemoryStream());
            db.FileStorage.Upload("b", "old.bin", new MemoryStream(new byte[LiteFileStream<string>.MAX_CHUNK_SIZE]));
            var info = db.FileStorage.FindById("b");
            db.BeginTrans();
            info.OpenWrite();
            db.Rollback();
            db.FileStorage.Download("b", new MemoryStream());
            BlockChunks(db, 1);

            Record.Exception(() =>
            {
                using var stream = info.OpenWrite();
                stream.Write(Content, 0, Content.Length);
            }).Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);

            Record.Exception(() => db.FileStorage.Download("b", new MemoryStream()))
                .Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_FORMAT);
        }

        /// <summary>The record is found whatever the mapper makes of its date.</summary>
        [Fact]
        public void Failed_write_leaves_no_mixed_file_with_a_date_converter()
        {
            var mapper = new BsonMapper();
            mapper.RegisterType<DateTime>(date => date.ToUniversalTime().Ticks, value => new DateTime(value.AsInt64, DateTimeKind.Utc).ToLocalTime());
            using var db = new LiteDatabase(new MemoryStream(), mapper);
            db.FileStorage.Upload("b", "old.bin", new MemoryStream(new byte[LiteFileStream<string>.MAX_CHUNK_SIZE]));
            BlockChunks(db, 1);

            Record.Exception(() =>
            {
                using var stream = db.FileStorage.OpenWrite("b", "new.bin");
                stream.Write(Content, 0, Content.Length);
            }).Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);

            Record.Exception(() => db.FileStorage.Download("b", new MemoryStream()))
                .Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_FORMAT);
        }

        /// <summary>An empty file has nothing to lose: its record is still true after a failed write.</summary>
        [Fact]
        public void Failed_write_leaves_an_empty_file_empty()
        {
            using var db = new LiteDatabase(new MemoryStream());
            db.FileStorage.Upload("b", "old.bin", new MemoryStream());
            BlockChunks(db);

            Record.Exception(() =>
            {
                using var stream = db.FileStorage.OpenWrite("b", "new.bin");
                stream.Write(Content, 0, Content.Length);
            }).Should().BeOfType<LiteException>();

            using var download = new MemoryStream();
            db.FileStorage.Download("b", download).Filename.Should().Be("old.bin");
            download.Length.Should().Be(0);
        }

        /// <summary>Chunks can outlive their record: writing the file replaces them.</summary>
        [Fact]
        public void Open_of_a_file_stream_removes_chunks_without_a_file_collection()
        {
            using var db = new LiteDatabase(new MemoryStream());
            db.FileStorage.Upload("b", "old.bin", new MemoryStream(new byte[LiteFileStream<string>.MAX_CHUNK_SIZE * 4]));
            db.DropCollection("_files").Should().BeTrue();

            using (var stream = db.FileStorage.OpenWrite("b", "new.bin")) stream.Write(Content, 0, Content.Length);

            using var download = new MemoryStream();
            db.FileStorage.Download("b", download);
            download.ToArray().Should().Equal(Content);
            db.GetCollection("_chunks").Count().Should().Be(3);
        }

        /// <summary>A writer around the stream flushes it when the using block ends: the block still throws the first error.</summary>
        [Fact]
        public void Failed_write_through_a_wrapper_is_what_the_using_block_throws()
        {
            using var db = new LiteDatabase(new MemoryStream());
            BlockChunks(db);
            Exception written = null;

            var failure = Record.Exception(() =>
            {
                using var stream = db.FileStorage.OpenWrite("b", "b.txt");
                using var writer = new StreamWriter(stream);
                try { writer.Write(new string('a', Content.Length)); }
                catch (Exception error)
                {
                    written = error;
                    throw;
                }
            });

            written.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
            failure.Should().BeSameAs(written);
            db.FileStorage.Exists("b").Should().BeFalse();
        }

        /// <summary>Arguments that a write refuses change nothing: the stream goes on and saves the right length.</summary>
        [Fact]
        public void Refused_arguments_of_a_file_write_do_not_count_as_written()
        {
            using var db = new LiteDatabase(new MemoryStream());
            using (var stream = db.FileStorage.OpenWrite("b", "b.bin"))
            {
                Record.Exception(() => stream.Write(Content, 0, Content.Length + 1)).Should().BeAssignableTo<ArgumentException>();
                stream.Write(Content, 0, 10);
            }
            using var download = new MemoryStream();
            db.FileStorage.Download("b", download).Length.Should().Be(10);
            download.Length.Should().Be(10);
        }

        /// <summary>
        /// A stream that is older than the transaction it writes in takes the file before the chunks, as other writers do:
        /// they wait for each other in turn.
        /// </summary>
        [Fact]
        public void Stream_opened_before_a_transaction_locks_the_file_first()
        {
            using var db = new LiteDatabase(new MemoryStream());
            db.Timeout = TimeSpan.FromSeconds(5);
            db.FileStorage.Upload("other", "other.bin", new MemoryStream(new byte[10]));
            using var opening = new ManualResetEventSlim();
            Task other;
            using (var stream = db.FileStorage.OpenWrite("b", "b.bin"))
            {
                db.BeginTrans().Should().BeTrue();
                stream.Write(Content, 0, Content.Length);
                other = Task.Run(() =>
                {
                    opening.Set();
                    using var second = db.FileStorage.OpenWrite("other", "second.bin");
                    second.Write(Content, 0, Content.Length);
                });
                opening.Wait(Bound).Should().BeTrue();
                other.Wait(200).Should().BeFalse("the transaction has the locks");
            }
            db.Commit().Should().BeTrue();
            other.Wait(Bound).Should().BeTrue();

            foreach (var id in new[] { "b", "other" })
            {
                using var download = new MemoryStream();
                db.FileStorage.Download(id, download);
                download.ToArray().Should().Equal(Content);
            }
        }

        /// <summary>A converter that stores numbers as text: a zero that does not go through it would make the record unreadable.</summary>
        [Fact]
        public void Failed_write_leaves_a_readable_record_with_a_number_converter()
        {
            var mapper = new BsonMapper();
            mapper.RegisterType<int>(value => value.ToString(), value => int.Parse(value.AsString));
            using var db = new LiteDatabase(new MemoryStream(), mapper);
            db.FileStorage.Upload("b", "old.bin", new MemoryStream(Content));

            db.FileStorage.OpenWrite("b", "new.bin").Abort();

            db.FileStorage.FindAll().Select(x => x.Id).Should().Equal("b");
            db.FileStorage.Upload("b", "new.bin", new MemoryStream(Content)).Filename.Should().Be("new.bin");
        }
    }
}
