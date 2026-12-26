using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    // Records of this engine in the log of a 5.x data file: whose they are, and which header they may replace.
    public partial class ForeignWal_Tests
    {
        /// <summary>The images of the first open of a 5.x pair whose log ends with intact records of this engine.</summary>
        private static List<(byte[] Data, byte[] Wal)> LegacyRecords(byte[] data, byte[] wal, string password, bool confirmed)
        {
            using var dataStream = new RecordingStream(data);
            using var logStream = new RecordingStream(wal);
            return Record(dataStream, logStream, () => new LiteEngine(Settings(dataStream, logStream, password, 4)).Dispose())
                .Where(x => x.Wal.Length > Preamble(password)).Where(x =>
                {
                    var journal = HeaderJournal.Read(new MemoryStream(ConvertedWalFiles.Plaintext(x.Wal, password)));
                    return journal != null && journal.Legacy && !journal.IntentOnly && journal.ConfirmsLegacyBackup == confirmed;
                }).ToList();
        }

        private static uint LastPage(byte[] data, string password) =>
            BitConverter.ToUInt32(ConvertedWalFiles.Plaintext(data, password), HeaderPage.P_LAST_PAGE_ID);

        [Fact]
        public void Footer_in_the_log_of_another_released_file_does_not_replace_the_header()
        {
            // The footer of the checkpoint of a 5.x log. It confirms no backup, but it still names the file.
            var images = LegacyRecords(ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db"),
                ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain-log.db"), null, confirmed: false);
            images.Should().NotBeEmpty();
            var other = ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "closed-plain.db");
            using var files = new Pair(null);
            foreach (var connection in Connections)
            {
                files.Install(other, images[0].Wal);
                files.RefusesTwice(connection);
            }
        }

        [Theory]
        [InlineData(HeaderPage.P_CREATION_TIME, 1)]
        [InlineData(HeaderPage.P_CREATION_TIME, -1)]
        [InlineData(HeaderPage.P_LAST_PAGE_ID, 1)]
        [InlineData(HeaderPage.P_LAST_PAGE_ID, -1)]
        public void Each_field_alone_shows_that_conversion_records_are_of_another_file(int field, int change)
        {
            var records = PlainRecords(out var plain);
            var other = (byte[])plain.Clone();
            var header = new BufferSlice(other, 0, PAGE_SIZE);
            // One page more or less, or another database of the same size.
            if (field == HeaderPage.P_LAST_PAGE_ID)
            {
                header.Write((uint)(header.ReadUInt32(field) + change), field);
                Array.Resize(ref other, other.Length + change * PAGE_SIZE);
            }
            else header.Write(header.ReadInt64(field) + change, field);
            using var files = new Pair(null);
            foreach (var wal in records)
            {
                files.Install(other, wal);
                files.RefusesTwice("direct");
                files.Open("direct").Message.Should().Contain("records of its conversion");
                files.Install(plain, wal);
                files.Open("direct").Should().BeNull("these are its own records");
            }
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Header_that_tore_at_conversion_is_repaired_from_its_records(string password)
        {
            // Nothing in such a header names a file, so the records are the only source of it.
            var data = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", password == null ? "plain.db" : "encrypted.db");
            var wal = LegacyRecords(data, new byte[0], password, confirmed: true).First(x => x.Data.SequenceEqual(data)).Wal;
            for (var i = 0; i < 512; i++) data[Preamble(password) + i] = 200;
            using var files = new Pair(password);
            files.Install(data, wal);
            files.Open("direct").Should().BeNull();
            using var db = files.Database("direct");
            db.GetCollectionNames().Should().NotBeEmpty();
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Checkpoint_that_grew_a_released_file_and_was_interrupted_continues(string password)
        {
            // The log grows the file from 1 page to 72. The footer has the header of the small file, and the
            // checkpoint copied the header of the large one: this is no other file.
            var name = password == null ? "plain" : "encrypted";
            var data = ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", name + ".db");
            var images = LegacyRecords(data, ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", name + "-log.db"), password, confirmed: false)
                .Where(x => LastPage(x.Data, password) != LastPage(data, password)).ToList();
            images.Should().NotBeEmpty();
            using var files = new Pair(password);
            files.Install(ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "closed-" + name + ".db"), new byte[0]);
            int expected;
            using (var db = files.Database("direct")) expected = db.GetCollectionNames().Sum(x => db.GetCollection(x).Count());
            expected.Should().BeGreaterThan(0);
            foreach (var image in new[] { images.First(), images.Last() })
            {
                files.Install(image.Data, image.Wal);
                using var db = files.Database("direct");
                db.GetCollectionNames().Sum(x => db.GetCollection(x).Count()).Should().Be(expected);
            }
        }

        [Theory]
        [InlineData(null, 2)]
        [InlineData("wal-secret", 2)]
        [InlineData(null, 1)]
        [InlineData("wal-secret", 1)]
        public void Checkpoint_whose_only_sync_was_lost_leaves_no_foreign_log(string password, int syncs)
        {
            using var data = new RecordingStream();
            using var log = new RecordingStream();
            byte[] old, checkpointed, footer;
            // A checkpoint with four syncs: the next generation does not accept the frames of this one.
            using (var engine = new LiteEngine(Settings(data, log, password, 4)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                Write(db, 0);
                db.Checkpoint();
                for (var value = 1; value <= 2; value++) Write(db, value);
                old = log.ToArray();
                db.Checkpoint();
            }
            using (var engine = new LiteEngine(Settings(data, log, password, syncs)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                checkpointed = data.ToArray();
                for (var value = 3; value <= 4; value++) Write(db, value);
                footer = Record(data, log, () => db.Checkpoint()).Where(x => x.Data.SequenceEqual(checkpointed)).Select(x => x.Wal)
                    .Last(x => HeaderJournal.Read(new MemoryStream(ConvertedWalFiles.Plaintext(x, password))) != null);
            }
            // The footer arrived. The truncation of the older log, the frames of transactions 3 and 4, and one old frame did not.
            var frames = (old.Length - Preamble(password)) / WalChecksum.FrameSize;
            var position = footer.Length - HeaderJournal.Size;
            position.Should().BeGreaterOrEqualTo(Preamble(password) + frames * WalChecksum.FrameSize);
            var torn = 0;
            for (var frame = frames / 2; frame < frames - 1; frame++)
            {
                var wal = (byte[])footer.Clone();
                Buffer.BlockCopy(Damage(old, password, frame), 0, wal, 0, old.Length);
                using var files = new Pair(password);
                files.Install(checkpointed, wal);
                files.Values("direct").Should().Equal(Enumerable.Repeat(2, Documents));
                torn++;
            }
            torn.Should().BeGreaterThan(1);
        }

        [Fact]
        public void Footer_of_the_previous_generation_shows_that_older_frames_are_obsolete()
        {
            // The header of the next generation is published. Its footer names the generation before it, which the
            // header still accepts, and that of a footer with a redo sequence also names one that it does not.
            var log = new Frames().Add(SaltA, 1, 1, 1).Add(SaltA, 2, 2, 1).Add(SaltA, 3, 3, 1).Tear(2);
            log.Beside(log.Footer(WalGeneration.Predecessor(OwnSalt), redoSequence: 1), 1, out _, 1, 0, 0).Should().Be(Obsoleted);
            log.Beside(HeaderJournal.Read(log.Log), 0, out _, 1, 0, 0).Should().Be(Missing, "without a redo sequence, the header accepts only its own salt");
        }

        [Fact]
        public void Rest_of_a_replayed_chain_is_obsolete_with_as_many_differences_as_torn_frames()
        {
            // The header names sequence 9 of the chain before it, and the next commits tore a frame of that chain.
            var previous = WalGeneration.Predecessor(OwnSalt);
            var log = new Frames().Add(previous, 1, 1, 1).Add(previous, 2, 2, 1).Add(previous, 3, 3, 1).Tear(1);
            log.Beside(null, 9, out _, 1, 1, 1).Should().Be(Obsoleted);
            log.Beside(null, 9, out _, 1, 0, 0).Should().Be(Obsoleted, "the torn frame can have held a newer version of page 3");
            log.Beside(null, 9, out _, 0, 0, 0).Should().Be(Missing);
        }

        [Fact]
        public void Overwritten_frame_before_a_footer_of_the_own_generation_hides_one_page()
        {
            var log = new Frames().Add(SaltA, 1, 1, 1).Add(SaltA, 2, 2, 1).Add(SaltA, 3, 3, 1).Add(OwnSalt, 9, 4, 1);
            var footer = log.Footer(OwnSalt);
            log.Beside(footer, 1, 0, 1, 1).Should().Be(Obsoleted);
            log.Beside(footer, 1, 0, 0, 1).Should().Be(Missing);
        }

        [Fact]
        public void Footer_with_a_redo_sequence_still_covers_its_own_generation()
        {
            var log = new Frames().Add(SaltA, 1, 1, 1).Add(SaltA, 2, 2, 1).Add(SaltA, 3, 3, 1).Tear(2);
            log.Beside(log.Footer(SaltA, redoSequence: 1), 1, 0, 0).Should().Be(Obsoleted);
        }

        [Fact]
        public void Plain_page_with_the_marker_and_content_is_named()
        {
            // The bytes where the password check would be are not blank, as in every page with content.
            var wal = new Frames().Add(SaltA, 1, 1, 1).Log.ToArray();
            for (var i = AesPreamble.CHECK_START; i < 100; i++) wal[i] = 7;
            using var files = new Pair("wal-secret");
            files.Install(Crash("wal-secret", 2, true).Data, wal);
            var error = files.Open("direct").Should().BeAssignableTo<LiteException>().Subject;
            error.ErrorCode.Should().Be(LiteException.NOT_ENCRYPTED);
            error.Message.Should().Contain("its log is not encrypted");
            files.AssertUnchanged();
        }
    }
}
