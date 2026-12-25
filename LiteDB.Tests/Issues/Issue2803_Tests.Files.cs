using System;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>What a failed or competing write of a stored file leaves behind.</summary>
    public partial class Issue2803_Tests
    {
        /// <summary>Another writer completes the file right after the delete of the old content: its record is not touched.</summary>
        [Fact]
        public void Open_of_a_file_stream_leaves_the_record_of_another_writer()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            using var other = new LiteDatabase(engine, disposeOnClose: false);
            var forwarding = new DispatchForwardingEngine(engine);
            using var db = new LiteDatabase(forwarding, disposeOnClose: false);
            db.FileStorage.Upload("b", "old.bin", new MemoryStream(new byte[10]));
            var uploads = 0;
            forwarding.BeforeUpdateMany = () =>
            {
                uploads++;
                other.FileStorage.Upload("b", "other.bin", new MemoryStream(Content));
            };

            Record.Exception(() =>
            {
                using var stream = db.FileStorage.OpenWrite("b", "mine.bin");
                stream.Write(Content, 0, Content.Length);
            }).Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);

            uploads.Should().Be(1);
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
    }
}
