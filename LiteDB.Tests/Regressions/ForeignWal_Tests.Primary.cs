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
        [InlineData(null, "rebuilt")]
        [InlineData("wal-secret", "rebuilt")]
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
                    // As a rebuild by 5.0.9 to 5.0.17 leaves it.
                    if (shape == "rebuilt") ConfirmHeader(x);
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

        private static void ConfirmHeader(byte[] data)
        {
            var header = new BufferSlice(data, 0, PAGE_SIZE);
            header.Write(1u, BasePage.P_TRANSACTION_ID);
            header.Write(true, BasePage.P_IS_CONFIRMED);
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Killed_conversion_of_a_file_that_an_older_5x_rebuilt_goes_on(string password)
        {
            var original = ConvertedWalFiles.Rewrite(
                ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", password == null ? "plain.db" : "encrypted.db"), password, ConfirmHeader);
            using var data = new RecordingStream(original);
            using var log = new RecordingStream();
            var images = Record(data, log, () => new LiteEngine(Settings(data, log, password, 4)).Dispose());
            images.Count.Should().BeGreaterThan(10);
            using var files = new Pair(password);
            files.Install(original, new byte[0]);
            string Rows()
            {
                using var db = files.Database("direct");
                return string.Join(";", db.GetCollectionNames().OrderBy(x => x).Select(x => x + db.GetCollection(x).Count()));
            }
            var expected = Rows();
            foreach (var image in images)
            {
                files.Install(image.Data, image.Wal);
                Rows().Should().Be(expected);
            }
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Torn_backup_of_a_header_that_an_older_5x_rebuilt_is_no_commit(string password)
        {
            var original = ConvertedWalFiles.Rewrite(
                ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", password == null ? "plain.db" : "encrypted.db"), password, ConfirmHeader);
            using var data = new RecordingStream(original);
            using var log = new RecordingStream();
            // The intent, its redo and the first page of the footer.
            var length = Preamble(password) + 3 * PAGE_SIZE;
            var image = Record(data, log, () => new LiteEngine(Settings(data, log, password, 4)).Dispose()).First(x => x.Wal.Length == length);
            HeaderJournal.Read(new MemoryStream(ConvertedWalFiles.Plaintext(image.Wal, password))).Prepared.Should().BeTrue();
            using var files = new Pair(password);
            for (var sectors = 0; sectors < 16; sectors++)
                foreach (var cut in new[] { false, true })
                {
                    var wal = image.Wal.Take(length - PAGE_SIZE + sectors * 512).Concat(new byte[cut ? 0 : PAGE_SIZE - sectors * 512]).ToArray();
                    files.Install(original, wal);
                    files.Open("direct").Should().BeNull("{0} sectors are written, cut {1}", sectors, cut);
                    using var db = files.Database("direct");
                    db.GetCollectionNames().Should().NotBeEmpty();
                }
        }

        [Theory]
        [InlineData(null, 0, false)]
        [InlineData("wal-secret", 0, false)]
        [InlineData(null, 16, false)]
        [InlineData("wal-secret", 16, false)]
        [InlineData("wal-secret", 4096, false)]
        [InlineData(null, 0, true)]
        [InlineData("wal-secret", 0, true)]
        public void Automatic_rebuild_reads_the_whole_5x_log(string password, int tail, bool blankPage)
        {
            using var files = new Pair(password);
            var entry = password == null ? "plain" : "encrypted";
            var data = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", entry + ".db");
            var wal = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", entry + "-log.db");
            // The first page of 16 zero bytes on disk reads as a blank page.
            if (blankPage) wal = wal.Take(Preamble(password)).Concat(new byte[PAGE_SIZE]).Concat(wal.Skip(Preamble(password))).ToArray();
            wal = wal.Concat(new byte[tail]).ToArray();
            string Rows(LiteDatabase db) => string.Join(";", db.GetCollectionNames().Where(x => x != "_rebuild_errors").OrderBy(x => x).Select(x => x + ":" +
                string.Join(",", db.GetCollection(x).FindAll().Select(y => y.ToString()))));
            files.Install(data, wal);
            string expected;
            using (var db = files.Database("direct")) expected = Rows(db);
            files.Install(ConvertedWalFiles.Rewrite(data, password, x => x[HeaderPage.P_INVALID_DATAFILE_STATE] = 1), wal);
            using (var db = new LiteDatabase(new ConnectionString { Filename = files.Filename, Password = password, AutoRebuild = true }))
            {
                Rows(db).Should().Be(expected);
                // Since #2953 the rebuild tells which bytes of the log it did not use.
                var reports = db.GetCollection("_rebuild_errors").FindAll().Select(x => x["message"].AsString).ToArray();
                if (blankPage) reports.Should().ContainSingle().Which.Should().StartWith("1 pages in the log are blank");
                else if (tail > 0) reports.Should().ContainSingle().Which.Should().Be($"The log ends within a page: its last {tail} bytes are not used");
                else reports.Should().BeEmpty();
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
            if (password != null) return;
            // A partial page behind it is no page.
            files.Install(original.Take(2 * PAGE_SIZE).Concat(new byte[40]).ToArray(), wal);
            files.RefusesTwice("direct");
            files.Open("direct").Message.Should().Contain("its log ends in a checkpoint");
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Footer_of_a_checkpoint_with_an_empty_log_is_no_database(string password)
        {
            // The conversion promotes the index format with an empty log.
            using var data = new RecordingStream(ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", password == null ? "plain.db" : "encrypted.db"));
            using var log = new RecordingStream();
            var image = Record(data, log, () => new LiteEngine(Settings(data, log, password, 4)).Dispose()).First(x =>
                x.Wal.Length == Preamble(password) + 2 * PAGE_SIZE &&
                ConvertedWalFiles.Plaintext(x.Wal, password)[HeaderPage.P_FILE_VERSION] >= HeaderPage.CHECKSUM_FILE_VERSION);
            using var files = new Pair(password);
            files.Install(null, image.Wal);
            files.Open("direct").Should().BeNull("the log commits nothing");
            // A power loss can tear the second page of the footer.
            foreach (var keep in new[] { 0, 512, 4096, PAGE_SIZE })
                foreach (var cut in new[] { false, true })
                {
                    files.Install(image.Data, image.Wal.Take(Preamble(password) + PAGE_SIZE + keep).Concat(new byte[cut ? 0 : PAGE_SIZE - keep]).ToArray());
                    files.Open("direct").Should().BeNull("{0} bytes of the second page are written, cut {1}", keep, cut);
                }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Automatic_rebuild_does_not_use_the_5x_log_of_another_database(bool own)
        {
            var data = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db");
            data[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            var commit = data.Take(PAGE_SIZE).ToArray();
            var header = new BufferSlice(commit, 0, PAGE_SIZE);
            header.Write(7u, BasePage.P_TRANSACTION_ID);
            header.Write(true, BasePage.P_IS_CONFIRMED);
            if (!own) commit[HeaderPage.P_CREATION_TIME] ^= 1;
            using var files = new Pair(null);
            files.Install(data, commit);
            for (var i = 0; i < 2; i++)
            {
                var error = Xunit.Record.Exception(() => new LiteDatabase($"Filename={files.Filename};Auto-Rebuild=true").Dispose());
                if (own) error.Should().BeNull();
                else
                {
                    error.Should().BeOfType<LiteException>().Which.Message.Should().Contain("commits the header of another database");
                    files.AssertUnchanged();
                }
            }
        }

        [Theory]
        [InlineData(null, "one page")]
        [InlineData("wal-secret", "plain")]
        [InlineData("wal-secret", "other password")]
        [InlineData("wal-secret", "start of an encrypted log")]
        [InlineData("wal-secret", "start of a plain log")]
        public void Other_kinds_of_log_beside_an_open_database_are_named_and_kept(string password, string kind)
        {
            var wal = kind == "one page" ? ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain-log.db").Take(PAGE_SIZE).ToArray() :
                Crash(kind.Contains("plain") ? null : "another", 7).Wal.Take(kind.StartsWith("start") ? 100 : int.MaxValue).ToArray();
            using var files = new Pair(password);
            files.Install(Crash(password, 1, checkpoint: true).Data, new byte[0]);
            var data = Pair.Read(files.Filename);
            using (var db = files.Database("direct"))
            {
                File.WriteAllBytes(files.LogName, wal);
                FluentActions.Invoking(() => Write(db, 9)).Should().Throw<Exception>().Which.ToString().Should()
                    .Contain("the log file 'test-log.db' " + (password == null ? "was put beside it while it was open" : "cannot be read with its password"));
            }
            Pair.Read(files.LogName).Should().Equal(wal);
            Pair.Read(files.Filename).Should().Equal(data);
            // One page of 5.x without a commit can go.
            if (password == null) return;
            files.Install(data, wal);
            files.RefusesTwice("direct", kind == "plain" ? LiteException.NOT_ENCRYPTED :
                kind.Contains("plain") ? LiteException.INVALID_DATABASE : LiteException.INVALID_PASSWORD);
            files.Open("direct").Message.Should().Contain("'test-log.db'");
        }

        [Theory]
        [InlineData(1)]
        [InlineData(PAGE_SIZE)]
        [InlineData(PAGE_SIZE + 1)]
        [InlineData(PAGE_SIZE + 16)]
        [InlineData(3 * PAGE_SIZE + 100)]
        public void Encrypted_log_with_nothing_but_zeros_is_empty(int length)
        {
            var data = Crash("wal-secret", 1, checkpoint: true).Data;
            using var files = new Pair("wal-secret");
            foreach (var connection in Connections)
            {
                // An unconverted file, too.
                files.Install(ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "encrypted.db"), new byte[length]);
                files.Open(connection).Should().BeNull();
                files.Install(data, new byte[length]);
                files.Open(connection).Should().BeNull();
                if (connection == "read-only") { files.AssertUnchanged(); continue; }
                files.Install(data, new byte[length]);
                using (var db = files.Database(connection)) Write(db, 3);
                files.Values("direct").Should().Equal(Enumerable.Repeat(3, Documents));
            }
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData(null, true)]
        [InlineData("wal-secret", false)]
        public void Log_that_appears_beside_an_open_database_is_not_overwritten(string password, bool renamed)
        {
            var (_, wal) = Crash(password, 7);
            using var files = new Pair(password);
            files.Install(Crash(password, 1, checkpoint: true).Data, new byte[0]);
            using (var db = files.Database("direct"))
            {
                db.GetCollection("docs").Count().Should().Be(Documents);
                if (renamed)
                {
                    File.WriteAllBytes(files.Filename + ".tmp", wal);
                    File.Move(files.Filename + ".tmp", files.LogName);
                }
                else File.WriteAllBytes(files.LogName, wal);
                for (var i = 0; i < 2; i++)
                    FluentActions.Invoking(() => Write(db, 9)).Should().Throw<Exception>().Which.ToString().Should().Contain("was put beside it while it was open");
                FluentActions.Invoking(() => db.Checkpoint()).Should().Throw<Exception>();
            }
            Pair.Read(files.LogName).Should().Equal(wal);
            File.Delete(files.LogName);
            files.Values("direct").Should().Equal(Enumerable.Repeat(1, Documents));
            using (var db = files.Database("direct")) Write(db, 9);
            files.Values("direct").Should().Equal(Enumerable.Repeat(9, Documents));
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
