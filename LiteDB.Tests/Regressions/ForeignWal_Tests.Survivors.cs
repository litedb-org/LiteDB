using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    public partial class ForeignWal_Tests
    {
        private static byte[] Encrypted(byte[] plain, string password)
        {
            using var stream = new MemoryStream();
            Encrypt(stream, plain, password);
            return stream.ToArray();
        }

        private static List<byte[]> Records(byte[] wal, string password)
        {
            // Every record of reclaimed slots, as offset in the plaintext log.
            var plain = ConvertedWalFiles.Plaintext(wal, password);
            return Enumerable.Range(0, plain.Length / WalChecksum.FrameSize)
                .Select(x => plain.Skip(x * WalChecksum.FrameSize).Take(WalChecksum.FrameSize).ToArray())
                .Where(x => BitConverter.ToUInt32(x, PAGE_SIZE + WalRetirement.RecordMarkerPosition) == WalRetirement.Magic).ToList();
        }

        [Theory]
        [InlineData(null, "time")]
        [InlineData(null, "impossible time")]
        [InlineData(null, "pages")]
        [InlineData("wal-secret", "time")]
        [InlineData("wal-secret", "pages")]
        public void Damaged_converted_header_of_another_file_is_not_replaced_by_conversion_records(string password, string difference)
        {
            var original = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", password == null ? "plain.db" : "encrypted.db");
            var start = Preamble(password);
            var image = LegacyRecords(original, new byte[0], password, confirmed: true)
                .First(x => !x.Data.Skip(start).Take(PAGE_SIZE).SequenceEqual(original.Skip(start).Take(PAGE_SIZE)));
            var data = ConvertedWalFiles.Plaintext(image.Data, password);
            var header = new BufferSlice(data, 0, PAGE_SIZE);
            // The checksum of the header no longer fits, so it is not a published one.
            if (difference == "time") header.Write(header.ReadInt64(HeaderPage.P_CREATION_TIME) + 1, HeaderPage.P_CREATION_TIME);
            else if (difference == "pages") header.Write(header.ReadUInt32(HeaderPage.P_LAST_PAGE_ID) + 1, HeaderPage.P_LAST_PAGE_ID);
            else header.Write(12345L, HeaderPage.P_CREATION_TIME);
            if (difference == "pages") Array.Resize(ref data, data.Length + PAGE_SIZE);
            using var files = new Pair(password);
            files.Install(Encrypted(data, password), image.Wal);
            files.RefusesTwice("direct");
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Damage_mark_does_not_make_the_footer_of_a_released_log_foreign(string password)
        {
            var (before, _) = Drain(password);
            var data = ConvertedWalFiles.Plaintext(before.Data, password);
            data[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            using var files = new Pair(password);
            files.Install(Encrypted(data, password), before.Wal);
            files.Open("direct").Should().BeNull();
        }

        // The salt of a file that a test encrypts is random, and one of 200 torn blocks looks like another copy. That is documented.
        private static void TearBlock(byte[] data, string password, int position)
        {
            var block = position / 16 * 16;
            var before = ConvertedWalFiles.Plaintext(data, password).Skip(block).Take(16).ToArray();
            for (var value = 1; value < 256; value++)
            {
                data[PAGE_SIZE + position] ^= (byte)value;
                var torn = ConvertedWalFiles.Plaintext(data, password).Skip(block).Take(16).ToArray();
                var year = block == HeaderPage.P_CREATION_TIME / 16 * 16
                    ? BitConverter.ToInt64(torn, HeaderPage.P_CREATION_TIME - block) / new DateTime(2, 1, 1).Ticks : 0;
                if ((year < 1990 || year > 2210) && torn.Count(x => x >= 0x80) >= 3 && torn.Where((x, i) => x != before[i]).Count() >= 12) return;
                data[PAGE_SIZE + position] ^= (byte)value;
            }
            throw new InvalidOperationException("No garbage found.");
        }

        [Fact]
        public void Garbage_in_the_time_does_not_excuse_other_differences()
        {
            const string password = "wal-secret";
            var (before, _) = Drain(password);
            using var files = new Pair(password);
            foreach (var difference in new[] { 0, 1 })
            {
                var data = ConvertedWalFiles.Plaintext(before.Data, password);
                data[HeaderPage.P_COLLECTIONS + 32] += (byte)difference;
                data = Encrypted(data, password);
                TearBlock(data, password, HeaderPage.P_CREATION_TIME);
                files.Install(data, before.Wal);
                if (difference == 0) files.Open("direct").Should().BeNull("one torn block");
                else files.RefusesTwice("direct");
            }
        }

        [Fact]
        public void Two_torn_writes_of_an_encrypted_header_leave_it_the_header_of_its_log()
        {
            const string password = "wal-secret";
            var (before, _) = Drain(password);
            using var files = new Pair(password);
            foreach (var first in new[] { HeaderPage.P_CREATION_TIME, HeaderPage.P_COLLECTIONS })
            {
                var data = (byte[])before.Data.Clone();
                TearBlock(data, password, first);
                TearBlock(data, password, HeaderPage.P_COLLECTIONS + 32);
                files.Install(data, before.Wal);
                files.Open("direct").Should().BeNull();
            }
        }

        [Theory]
        [InlineData(HeaderPage.P_FREE_EMPTY_PAGE_ID)]
        [InlineData(EnginePragmas.P_USER_VERSION)]
        [InlineData(HeaderPage.P_COLLECTIONS + 5)]
        public void One_field_of_another_encrypted_copy_is_no_garbage(int field)
        {
            const string password = "wal-secret";
            var (before, _) = Drain(password);
            var data = ConvertedWalFiles.Plaintext(before.Data, password);
            for (var i = field; i < field + 4; i++) data[i] ^= 0xA5;
            using var files = new Pair(password);
            files.Install(Encrypted(data, password), before.Wal);
            files.RefusesTwice("direct");
        }

        [Theory]
        [InlineData(null)]
        [InlineData("wal-secret")]
        public void Other_text_in_a_whole_block_of_the_collections_is_no_garbage(string password)
        {
            var (before, _) = Drain(password);
            var data = ConvertedWalFiles.Plaintext(before.Data, password);
            // In a file that is not encrypted, no byte is garbage of a torn block.
            for (var i = 0; i < 16; i++) data[HeaderPage.P_COLLECTIONS + 32 + i] = (byte)((password == null ? 0xC0 : 'a') + i);
            using var files = new Pair(password);
            files.Install(password == null ? data : Encrypted(data, password), before.Wal);
            files.RefusesTwice("direct");
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Blank_sector_before_the_converted_header_is_written_is_replaced(string password)
        {
            var data = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", password == null ? "plain.db" : "encrypted.db");
            var image = LegacyRecords(data, new byte[0], password, confirmed: true).First(x => x.Data.SequenceEqual(data));
            Array.Clear(image.Data, Preamble(password) + 1024, 512);
            using var files = new Pair(password);
            files.Install(image.Data, image.Wal);
            files.Open("direct").Should().BeNull();
        }

        [Fact]
        public void Torn_time_while_the_converted_header_is_written_is_no_other_file()
        {
            // The time of the creation and the last page share an AES block, so both are garbage.
            const string password = "wal-secret";
            var original = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "encrypted.db");
            var image = LegacyRecords(original, new byte[0], password, confirmed: true)
                .First(x => !x.Data.Skip(PAGE_SIZE).Take(PAGE_SIZE).SequenceEqual(original.Skip(PAGE_SIZE).Take(PAGE_SIZE)));
            image.Data[PAGE_SIZE + HeaderPage.P_CREATION_TIME] ^= 1;
            using var files = new Pair(password);
            files.Install(image.Data, image.Wal);
            files.Open("direct").Should().BeNull();
        }

        [Fact]
        public void Blank_sector_of_a_header_that_was_being_copied_is_replaced()
        {
            // Bytes behind the list of the collections: released engines copy them as they are.
            var data = ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "plain.db");
            var wal = ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "plain-log.db");
            void Mark(byte[] bytes, int header)
            {
                // An unused list is all zero, so a byte behind it needs a list, if only an empty one.
                if (bytes[header + HeaderPage.P_COLLECTIONS] == 0) bytes[header + HeaderPage.P_COLLECTIONS] = 5;
                bytes[header + 1000] = 7;
            }
            for (var i = 0; i < wal.Length; i += PAGE_SIZE)
                if (wal[i + BasePage.P_PAGE_TYPE] == (byte)PageType.Header && BitConverter.ToUInt32(wal, i) == 0) Mark(wal, i);
            Mark(data, 0);
            var images = LegacyRecords(data, wal, null, confirmed: false);
            var copied = images.First(x => !x.Data.Take(PAGE_SIZE).SequenceEqual(images[0].Data.Take(PAGE_SIZE)));
            copied.Data[1000].Should().Be(7);
            Array.Clear(copied.Data, 512, 512);
            using var files = new Pair(null);
            files.Install(copied.Data, copied.Wal);
            files.Open("direct").Should().BeNull();
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Records_of_an_older_generation_behind_the_own_frames_do_not_stop_the_open(string password)
        {
            // A power loss undid the truncation behind the first commit of the next generation.
            var (_, _, data, wal) = Reclaimed(password);
            using var files = new Pair(password);
            files.Install(data, wal);
            byte[] newer;
            using (var db = files.Database("direct"))
            {
                db.CheckpointSize = 0;
                db.Checkpoint();
                Write(db, 8);
                data = Pair.Read(files.Filename);
                newer = Pair.Read(files.LogName);
            }
            newer.Length.Should().BeLessThan(wal.Length);
            var mixed = newer.Concat(wal.Skip(newer.Length)).ToArray();
            Records(mixed, password).Should().NotBeEmpty();
            files.Install(data, mixed);
            files.Values("direct").Should().Equal(Enumerable.Repeat(8, Documents));
        }

        [Fact]
        public void Damaged_record_that_was_never_published_proves_no_newer_copy()
        {
            using var data = new RecordingStream();
            using var log = new RecordingStream();
            using var engine = new LiteEngine(Settings(data, log, null, 4));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            Write(db, 0);
            db.Checkpoint();
            Write(db, 1);
            var images = Record(data, log, () => BesideReader(db, () => { Write(db, 2); Write(db, 3); db.Checkpoint(); }));
            var image = images.First(x => Records(x.Wal, null).Count != 0);
            var record = Enumerable.Range(0, image.Wal.Length / WalChecksum.FrameSize).First(x =>
                BitConverter.ToUInt32(image.Wal, x * WalChecksum.FrameSize + PAGE_SIZE + WalRetirement.RecordMarkerPosition) == WalRetirement.Magic);
            // The transaction of the first slot in it.
            image.Wal[record * WalChecksum.FrameSize + WalRetirement.EntriesPosition + 12] ^= 1;
            using var files = new Pair(null);
            files.Install(image.Data, image.Wal);
            files.Values("direct").Should().Equal(Enumerable.Repeat(3, Documents));
        }

        [Fact]
        public void Reclaimed_slots_that_were_all_written_again_show_the_older_copy()
        {
            // No slot is blank: only the transaction in it tells that it was used again.
            using var files = new Pair(null);
            byte[] older, wal;
            using (var db = files.Database("direct"))
            {
                db.CheckpointSize = 0;
                Write(db, 0);
                db.Checkpoint();
                Write(db, 1);
                older = Pair.Read(files.Filename);
                BesideReader(db, () =>
                {
                    Write(db, 2);
                    Write(db, 3);
                    db.Checkpoint();
                    db.GetCollection("more").Insert(Enumerable.Range(1, 300).Select(id => new BsonDocument { ["_id"] = id, ["payload"] = new string('y', 700) }));
                });
                wal = Pair.Read(files.LogName);
            }
            var record = new BufferSlice(Records(wal, null).Single(), 0, PAGE_SIZE);
            for (var i = 0; i < record.ReadInt32(48); i++)
            {
                var position = WalRetirement.Decode(record, WalRetirement.EntriesPosition + i * WalRetirement.EntrySize).Position;
                WalChecksum.IsFrame(wal.Skip((int)(position / PAGE_SIZE * WalChecksum.FrameSize)).Take(WalChecksum.FrameSize).ToArray(), position).Should().BeTrue();
            }
            files.Install(older, wal);
            files.RefusesTwice("direct");
        }

        [Fact]
        public void Footer_of_an_older_log_does_not_hide_that_the_header_needs_its_own_log()
        {
            using var data = new RecordingStream();
            using var log = new RecordingStream();
            using var engine = new LiteEngine(Settings(data, log, null, 4));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            void Other(int value) => db.GetCollection("other").Upsert(new BsonDocument { ["_id"] = 1, ["value"] = value });
            Write(db, 0);
            Other(0);
            db.Checkpoint();
            Write(db, 1);
            var older = Record(data, log, () => db.Checkpoint()).Select(x => x.Wal)
                .Last(x => x.Length != 0 && HeaderJournal.Read(new MemoryStream(x)) != null);
            Other(1);
            BesideReader(db, () => { for (var value = 2; value <= 4; value++) { Other(value); db.Checkpoint(); } });
            using var files = new Pair(null);
            files.Install(data.ToArray(), older);
            files.RefusesTwice("direct");
            files.Open("direct").Message.Should().Contain("its data file continues in its own log");
        }
    }
}
