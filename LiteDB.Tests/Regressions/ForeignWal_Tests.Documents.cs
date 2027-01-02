using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    // Who writes documents controls the bytes in a page, besides its header, and in a page of 5.x nothing is random.
    public partial class ForeignWal_Tests
    {
        private const int ForgedFrame = 5;

        [Theory]
        [InlineData(null, "direct")]
        [InlineData("wal-secret", "direct")]
        [InlineData(null, "shared")]
        [InlineData(null, "read-only")]
        public void Document_with_the_bytes_of_a_trailer_does_not_hide_a_database_with_the_name_of_the_log(string password, string connection)
        {
            byte[] database;
            using (var other = new Pair(password))
            {
                using (var db = other.Database("direct"))
                    for (var i = 0; i < 10; i++) db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = i, ["b"] = new byte[7000] });
                database = ConvertedWalFiles.Rewrite(Pair.Read(other.Filename), password, x =>
                {
                    var trailer = new BufferSlice(x, ForgedFrame * WalChecksum.FrameSize + PAGE_SIZE, WalChecksum.MetadataSize);
                    trailer.Write(WalChecksum.Magic, 0);
                    trailer.Write((long)ForgedFrame * PAGE_SIZE, 24);
                    PageChecksum.Write(new BufferSlice(x, trailer.Offset / PAGE_SIZE * PAGE_SIZE, PAGE_SIZE));
                    WalChecksum.IsTrailer(trailer, ForgedFrame * PAGE_SIZE).Should().BeTrue();
                });
            }
            using var files = new Pair(password);
            foreach (var data in new[] { null, Crash(password, 1, checkpoint: true).Data })
            {
                if (data == null && connection == "read-only") continue;
                files.Install(data, database);
                files.RefusesTwice(connection);
                files.Open(connection).Message.Should().Contain("a database of its own");
            }
        }

        /// <summary>Puts a whole valid frame into the content of the pages of this 5.x file.</summary>
        private static byte[] Forge(byte[] pages, bool confirmed)
        {
            var bytes = pages.ToArray();
            var frame = bytes.Skip(ForgedFrame * WalChecksum.FrameSize).Take(WalChecksum.FrameSize).ToArray();
            var page = new BufferSlice(frame, 0, PAGE_SIZE);
            page.Write(confirmed, BasePage.P_IS_CONFIRMED);
            var checksums = new WalChecksum();
            checksums.Reset(SaltA);
            checksums.Prepare(page, new BufferSlice(frame, PAGE_SIZE, WalChecksum.MetadataSize), ForgedFrame * PAGE_SIZE);
            WalChecksum.IsFrame(frame, ForgedFrame * PAGE_SIZE).Should().BeTrue();
            Buffer.BlockCopy(frame, 0, bytes, ForgedFrame * WalChecksum.FrameSize, frame.Length);
            for (var i = 0; i < bytes.Length; i += PAGE_SIZE)
                bytes.Skip(i).Take(PAGE_HEADER_SIZE).Should().Equal(pages.Skip(i).Take(PAGE_HEADER_SIZE), "documents are no page headers");
            return bytes;
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Document_with_a_whole_frame_stops_no_open_of_its_5x_database(bool confirmed)
        {
            using var files = new Pair(null);
            files.Install(ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "plain.db"),
                Forge(ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "plain-log.db"), confirmed));
            // The frame overwrote text, which the index migration behind this check reads.
            files.Open("direct").Should().BeOfType<LiteException>().Which.InnerException.Should().BeOfType<System.Text.DecoderFallbackException>();
        }

        [Fact]
        public void Footer_shows_that_the_commits_of_a_5x_log_were_copied()
        {
            // A 5.x log with a frame in a document, which the conversion of its own file sealed.
            var log = new Frames().Add(SaltA, 1, 1, 1).Add(SaltA, 2, 2, 1);
            Buffer.BlockCopy(ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "plain-log.db"), 0, log.Log.GetBuffer(), 0, WalChecksum.FrameSize);
            log.Log.GetBuffer()[BasePage.P_IS_CONFIRMED] = 1;
            ForeignWal.HoldsUnreadableCommits(log.Log).Should().BeTrue();
            log.Beside(log.Footer(SaltA), 1, 1).Should().Be(Obsoleted);
            // The same without a frame in a document.
            log = new Frames().Add(SaltA, 1, 1, 1);
            Buffer.BlockCopy(ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "plain-log.db"), 0, log.Log.GetBuffer(), 0, WalChecksum.FrameSize);
            log.Log.GetBuffer()[BasePage.P_IS_CONFIRMED] = 1;
            log.Beside(null, 0).Should().Be(ForeignWal.Content.UnreadableCommits);
            log.Beside(log.Footer(SaltA), 0).Should().Be(ForeignWal.Content.Ordinary);
        }

        [Fact]
        public void Document_with_a_trailer_in_a_damaged_page_stops_no_open_of_its_5x_database()
        {
            var original = ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "plain-log.db");
            var wal = original.ToArray();
            var trailer = new BufferSlice(wal, 11 * WalChecksum.FrameSize + PAGE_SIZE, WalChecksum.MetadataSize);
            trailer.Write(WalChecksum.Magic, 0);
            trailer.Write(11L * PAGE_SIZE, 24);
            // The page that holds it lost its header, as a torn write leaves it.
            Array.Clear(wal, trailer.Offset / PAGE_SIZE * PAGE_SIZE, PAGE_HEADER_SIZE);
            var damaged = original.ToArray();
            Array.Clear(damaged, trailer.Offset / PAGE_SIZE * PAGE_SIZE, PAGE_HEADER_SIZE);
            using var files = new Pair(null);
            var data = ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "plain.db");
            files.Install(data, damaged);
            var expected = files.Open("direct");
            files.Install(data, wal);
            files.Open("direct")?.Message.Should().Be(expected?.Message, "the bytes of a trailer in a document change nothing");
            (expected?.Message ?? "").Should().NotContain("converted");
        }

        [Theory]
        [InlineData("plain-log.db", false)]
        [InlineData("plain-log.db", true)]
        [InlineData("closed-plain.db", false)]
        [InlineData("closed-plain.db", true)]
        public void Document_with_a_whole_frame_does_not_hide_the_5x_file_that_it_is_in(string entry, bool confirmed)
        {
            using var files = new Pair(null);
            foreach (var connection in Connections)
            {
                files.Install(Crash(null, 1, checkpoint: true).Data, Forge(ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", entry), confirmed));
                files.RefusesTwice(connection);
            }
        }

        [Theory]
        [InlineData(null, 0)]
        [InlineData("wal-secret", 0)]
        [InlineData(null, 512)]
        [InlineData("wal-secret", 512)]
        [InlineData(null, PAGE_SIZE)]
        [InlineData(null, 2 * PAGE_SIZE + 512)]
        public void Log_whose_start_looks_like_5x_keeps_its_other_commits(string password, int released)
        {
            var (_, wal) = Crash(password, 7);
            wal = ConvertedWalFiles.Rewrite(wal, password, x =>
            {
                // Only the format of the first page, or the first pages of a 5.x log.
                if (released == 0) x[BasePage.P_PAGE_FORMAT] = 0;
                else Buffer.BlockCopy(ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "plain-log.db"), 0, x, 0, released);
            });
            using var files = new Pair(password);
            foreach (var connection in Connections)
            {
                files.Install(Crash(password, 1, checkpoint: true).Data, wal);
                files.RefusesTwice(connection);
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("wal-secret")]
        public void Numbers_in_documents_do_not_hide_the_commits_behind_a_damaged_first_frame(string password)
        {
            // The place where a 5.x log has its next page is inside every one of these documents.
            byte[] Numbers(byte value) => Enumerable.Range(0, 8000).Select(i => i % 4 == 0 ? value : (byte)0).ToArray();
            var inside = 0;
            for (var shift = 0; shift < 4; shift++)
            {
                // The alignment of the numbers in the page depends on the length of the name, its end on the rest.
                var name = new string('n', 1 + shift);
                byte[] data, wal;
                using (var source = new Pair(password))
                using (var db = source.Database("direct"))
                {
                    void Update(byte value)
                    {
                        for (var i = 1; i <= 6; i++) db.GetCollection("c").Upsert(new BsonDocument { ["_id"] = i, [name] = Numbers(value).Concat(Numbers(value).Take(88)).ToArray() });
                    }
                    db.CheckpointSize = 0;
                    Update(4);
                    db.Checkpoint();
                    data = Pair.Read(source.Filename);
                    Update(3);
                    db.Checkpoint();
                    Update(1);
                    wal = Pair.Read(source.LogName);
                }
                wal = ConvertedWalFiles.Rewrite(wal, password, x => x[4000] ^= 1);
                using var plain = new MemoryStream(ConvertedWalFiles.Plaintext(wal, password));
                var frames = (int)(plain.Length / WalChecksum.FrameSize);
                if (Enumerable.Range(1, frames - 1).All(i => ForeignWal.IsInReleasedPage(plain, i) ||
                    !WalChecksum.IsFrame(plain.ToArray().Skip(i * WalChecksum.FrameSize).Take(WalChecksum.FrameSize).ToArray(), i * PAGE_SIZE))) inside++;
                using var files = new Pair(password);
                files.Install(data, wal);
                files.RefusesTwice("direct");
            }
            inside.Should().BeGreaterThan(0, "one alignment must look like pages of 5.x everywhere");
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Start_of_a_database_over_a_log_with_a_footer_does_not_hide_its_commits(string password)
        {
            using var data = new RecordingStream();
            using var log = new RecordingStream();
            using var engine = new LiteEngine(Settings(data, log, password, 4));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            Write(db, 0);
            db.Checkpoint();
            var old = data.ToArray();
            Write(db, 1);
            db.Checkpoint();
            for (var value = 2; value < 9; value++) Write(db, value);
            var wal = Record(data, log, () => db.Checkpoint()).First(x => x.Wal.Length > Preamble(password) &&
                HeaderJournal.Read(new MemoryStream(ConvertedWalFiles.Plaintext(x.Wal, password))) != null).Wal;
            using var files = new Pair(password);
            foreach (var length in new[] { 512, PAGE_SIZE })
            {
                files.Install(old, ConvertedWalFiles.Rewrite(wal, password, x =>
                    Buffer.BlockCopy(ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "closed-plain.db"), 0, x, 0, length)));
                files.RefusesTwice("direct");
            }
        }

        [Theory]
        [InlineData(PAGE_SIZE)]
        [InlineData(WalChecksum.FrameSize)]
        [InlineData(3 * PAGE_SIZE)]
        public void Converted_log_whose_start_is_from_5x_is_not_replayed_over_a_5x_file(int length)
        {
            var wal = Crash(null, 7).Wal;
            Buffer.BlockCopy(ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "plain-log.db"), 0, wal, 0, length);
            using var files = new Pair(null);
            files.Install(ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "closed-plain.db"), wal);
            files.RefusesTwice("direct");
        }

        [Fact]
        public void Document_with_a_whole_frame_does_not_hide_a_v6_database()
        {
            byte[] database;
            using (var other = new Pair(null))
            {
                using (var db = other.Database("direct"))
                    for (var i = 0; i < 10; i++) db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = i, ["b"] = new byte[7000] });
                database = Forge(Pair.Read(other.Filename), confirmed: false);
            }
            using var files = new Pair(null);
            files.Install(Crash(null, 1, checkpoint: true).Data, database);
            files.RefusesTwice("direct");
            files.Open("direct").Message.Should().Contain("a database of its own");
        }

        [Theory]
        [InlineData(0, true)]
        [InlineData(PAGE_SIZE, true)]
        [InlineData(12 * PAGE_SIZE, false)]
        public void Damaged_page_and_a_document_with_a_frame_do_not_hide_a_5x_log(int damaged, bool whole)
        {
            var original = ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "plain-log.db");
            var wal = Forge(original, confirmed: false);
            if (!whole)
            {
                // The trailer alone, in the page that is damaged.
                wal = original;
                var trailer = new BufferSlice(wal, 11 * WalChecksum.FrameSize + PAGE_SIZE, WalChecksum.MetadataSize);
                trailer.Write(WalChecksum.Magic, 0);
                trailer.Write(11L * PAGE_SIZE, 24);
            }
            Array.Clear(wal, damaged, 512);
            using var files = new Pair(null);
            foreach (var data in new[] { null, Crash(null, 1, checkpoint: true).Data })
            {
                files.Install(data, wal);
                files.RefusesTwice("direct");
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("wal-secret")]
        public void Short_log_that_cannot_be_read_is_named(string data)
        {
            using var files = new Pair("wal-secret");
            files.Install(data == null ? null : Crash(data, 1, checkpoint: true).Data, Crash("another", 1).Wal.Take(100).ToArray());
            files.RefusesTwice("direct", LiteException.INVALID_PASSWORD);
            files.Open("direct").Message.Should().Contain("'test-log.db'");
        }

        [Fact]
        public void Unreadable_first_page_without_a_frame_stops_one_open_only()
        {
            using var files = new Pair("wal-secret");
            files.Install(Crash("wal-secret", 1, checkpoint: true).Data, Crash("another", 1).Wal.Take(PAGE_SIZE).ToArray());
            FluentActions.Invoking(() => { using var db = files.Database("direct"); db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1000 }); })
                .Should().Throw<LiteException>().Which.Message.Should().Contain("'test-log.db'");
            using (var db = files.Database("direct"))
            {
                db.GetCollection("docs").Count().Should().BeGreaterThan(0);
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1000 });
            }
            files.Open("direct").Should().BeNull();
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Header_that_an_interrupted_conversion_repaired_is_not_replaced_by_another(string password)
        {
            // Every state of the conversion of a 5.x file with a log, and of the recovery of each of them.
            var entry = password == null ? "plain" : "encrypted";
            var states = new[] { (Data: ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", entry + ".db"), Wal: ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", entry + "-log.db")) }.ToList();
            for (int round = 0, first = 0; round < 2; round++)
            {
                var last = states.Count;
                for (; first < last; first++)
                {
                    using var data = new RecordingStream(states[first].Data);
                    using var log = new RecordingStream(states[first].Wal);
                    states.AddRange(Record(data, log, () => new LiteEngine(Settings(data, log, password, 4)).Dispose()).Select(x => (x.Data, x.Wal)));
                }
            }
            using var otherData = new RecordingStream();
            using var otherLog = new RecordingStream();
            byte[] foreign;
            using (var engine = new LiteEngine(Settings(otherData, otherLog, password, 4)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                Write(db, 5);
                foreign = Record(otherData, otherLog, () => db.Checkpoint()).First(x => x.Wal.Length > Preamble(password) &&
                    HeaderJournal.Read(new MemoryStream(ConvertedWalFiles.Plaintext(x.Wal, password))) != null).Wal;
            }
            using var files = new Pair(password);
            var released = states.Select(x => x.Data).GroupBy(Convert.ToBase64String).Select(x => x.First()).Where(x =>
                ConvertedWalFiles.Plaintext(x, password)[HeaderPage.P_FILE_VERSION] < HeaderPage.CHECKSUM_FILE_VERSION).ToArray();
            released.Length.Should().BeGreaterThan(2);
            foreach (var data in released)
            {
                files.Install(data, foreign);
                files.RefusesTwice("direct");
            }
        }

        [Theory]
        [InlineData(512)]
        [InlineData(PAGE_SIZE)]
        public void Encrypted_log_that_begins_with_zeros_is_not_blank(int zeros)
        {
            var (data, wal) = Crash("wal-secret", 3);
            Array.Clear(wal, 0, zeros);
            using var files = new Pair("wal-secret");
            foreach (var connection in Connections)
            {
                files.Install(data, wal);
                files.RefusesTwice(connection, LiteException.NOT_ENCRYPTED);
            }
        }

        [Theory]
        [InlineData(PAGE_SIZE + 1)]
        [InlineData(3 * PAGE_SIZE)]
        public void Interrupted_start_of_a_log_of_zeros_goes_on(int length)
        {
            foreach (var released in new[] { false, true })
            {
                var original = released ? ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "encrypted.db") : Crash("wal-secret", 1, checkpoint: true).Data;
                using var data = new RecordingStream(original);
                using var log = new RecordingStream(new byte[length]);
                var images = Record(data, log, () =>
                {
                    using var engine = new LiteEngine(Settings(data, log, "wal-secret", 4));
                    using var db = new LiteDatabase(engine, disposeOnClose: false);
                    db.GetCollection("new").Insert(new BsonDocument { ["_id"] = 1 });
                });
                images.Count.Should().BeGreaterThan(5);
                using var files = new Pair("wal-secret");
                foreach (var image in images)
                {
                    files.Install(image.Data, image.Wal);
                    files.Open("direct").Should().BeNull();
                }
            }
        }
    }
}
