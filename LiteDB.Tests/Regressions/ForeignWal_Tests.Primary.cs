using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    // The header at the end of a log is not written over the header of another data file.
    public partial class ForeignWal_Tests
    {
        /// <summary>The log of a process that ended while its checkpoint wrote the data file.</summary>
        private static byte[] LogWithFooter(string password) => CheckpointImages(password, 4, out _)
            .Last(x => x.Wal.Length > Preamble(password) && HeaderJournal.Read(new MemoryStream(ConvertedWalFiles.Plaintext(x.Wal, password))) != null).Wal;

        [Theory]
        [InlineData(null, "whole")]
        [InlineData(null, "free page")]
        [InlineData(null, "blank pages")]
        [InlineData(null, "header only")]
        [InlineData(null, "two pages")]
        [InlineData("wal-secret", "free page")]
        [InlineData("wal-secret", "header only")]
        public void Header_of_another_database_does_not_replace_that_of_a_5x_file(string password, string shape)
        {
            var file = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", password == null ? "plain.db" : "encrypted.db");
            var data = shape == "header only" ? file.Take(Preamble(password) + PAGE_SIZE).ToArray() :
                shape == "two pages" ? file.Take(Preamble(password) + 2 * PAGE_SIZE).ToArray() :
                ConvertedWalFiles.Rewrite(file, password, x =>
                {
                    if (shape == "free page") x[2 * PAGE_SIZE + BasePage.P_PAGE_TYPE] = (byte)PageType.Empty;
                    if (shape == "blank pages") Array.Clear(x, 2 * PAGE_SIZE, x.Length - 2 * PAGE_SIZE);
                });
            using var files = new Pair(password);
            files.Install(data, LogWithFooter(password));
            foreach (var connection in Connections)
            {
                files.RefusesTwice(connection);
                files.Open(connection).Message.Should().Contain("its log ends in a checkpoint that does not belong to this data file")
                    .And.Contain(Path.GetFileName(files.LogName)).And.Contain("put back the one that");
            }
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Older_5x_copy_without_pages_does_not_get_the_header_of_its_converted_file(string password)
        {
            // The creation time is the same, and no page of this copy was written after the conversion.
            using var files = new Pair(password);
            var original = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", password == null ? "plain.db" : "encrypted.db");
            byte[] wal = null;
            using (var data = new RecordingStream(original))
            using (var log = new RecordingStream())
            using (var engine = new LiteEngine(Settings(data, log, password, 4)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                Write(db, 5);
                data.Changed = () => wal ??= log.ToArray();
                db.Checkpoint();
                data.Changed = null;
            }
            files.Install(original.Take(Preamble(password) + PAGE_SIZE).ToArray(), wal);
            files.RefusesTwice("direct");
        }

        [Theory]
        [InlineData(17)]
        [InlineData(5)]
        [InlineData(100)]
        public void Encrypted_log_that_kept_only_its_length_opens(int length)
        {
            var data = Crash("wal-secret", 3, checkpoint: true).Data;
            using var files = new Pair("wal-secret");
            foreach (var connection in new[] { "read-only", "direct" })
            {
                files.Install(data, new byte[length]);
                files.Values(connection).Should().Equal(Enumerable.Repeat(3, Documents));
            }
            using (var db = files.Database("direct")) Write(db, 4);
            files.Values("direct").Should().Equal(Enumerable.Repeat(4, Documents));
        }

        /// <summary>A caller's stream can fail with anything.</summary>
        private sealed class UnsyncableData : MemoryStream, IDurableStream
        {
            internal bool Fail;

            public void FlushToDisk()
            {
                if (Fail) throw new InvalidOperationException("sync failed");
            }
        }

        [Fact]
        public void Any_failed_sync_of_a_new_header_stops_the_engine_before_the_first_frame()
        {
            using var data = new UnsyncableData();
            using (new LiteEngine(new EngineSettings { DataStream = data, LogStream = new MemoryStream() })) { }
            using var log = new MemoryStream();
            using var engine = new LiteEngine(new EngineSettings { DataStream = data, LogStream = log });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            data.Fail = true;
            FluentActions.Invoking(() => Write(db, 1)).Should().Throw<IOException>()
                .Where(x => x.InnerException is InvalidOperationException && x.InnerException.Message == "sync failed");
            log.Length.Should().Be(0);
            data.Fail = false;
            FluentActions.Invoking(() => Write(db, 2)).Should().Throw<IOException>("the engine stopped");
        }
    }
}
