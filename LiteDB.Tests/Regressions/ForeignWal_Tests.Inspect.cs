using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    // The decision itself, on logs written frame by frame: which transaction, version and generation counts.
    public partial class ForeignWal_Tests
    {
        private static readonly byte[] OwnSalt = Enumerable.Repeat((byte)0x11, 16).ToArray();
        private static readonly byte[] SaltA = Enumerable.Repeat((byte)0x22, 16).ToArray();
        private static readonly byte[] SaltB = Enumerable.Repeat((byte)0x33, 16).ToArray();

        /// <summary>A plaintext log. A frame's position is its index, whatever generation wrote it.</summary>
        private sealed class Frames
        {
            internal readonly MemoryStream Log = new MemoryStream();
            private readonly System.Collections.Generic.Dictionary<byte[], WalChecksum> _generations = new System.Collections.Generic.Dictionary<byte[], WalChecksum>();

            internal Frames Add(byte[] salt, uint transaction, uint page, byte value, bool confirmed = true)
            {
                if (!_generations.TryGetValue(salt, out var checksums))
                {
                    _generations.Add(salt, checksums = new WalChecksum());
                    checksums.Reset(salt);
                }
                var frame = new byte[WalChecksum.FrameSize];
                var slice = new BufferSlice(frame, 0, PAGE_SIZE);
                Buffer.BlockCopy(page == 0 ? Header(OwnSalt, value) : Page(page, value), 0, frame, 0, PAGE_SIZE);
                slice.Write(transaction, BasePage.P_TRANSACTION_ID);
                slice.Write(confirmed, BasePage.P_IS_CONFIRMED);
                var position = Log.Length / WalChecksum.FrameSize * PAGE_SIZE;
                var prepared = checksums.Prepare(slice, new BufferSlice(frame, PAGE_SIZE, WalChecksum.MetadataSize), position);
                checksums.Accept(slice, position, prepared);
                Log.Position = Log.Length;
                Log.Write(frame, 0, frame.Length);
                return this;
            }

            internal Frames Tear(int frame) { Log.GetBuffer()[frame * WalChecksum.FrameSize + 400] ^= 1; return this; }

            internal HeaderJournal Footer(byte[] salt, uint redoSequence = 0)
            {
                WalPadding.Pad(Log, Log.Length, initialize: true);
                var checksums = new WalChecksum();
                checksums.Reset(salt);
                HeaderJournal.Write(Log, Header(salt, 0, redoSequence), false, checksums, verifiedBody: 0);
                return HeaderJournal.Read(Log);
            }

            internal ForeignWal.Content Beside(HeaderJournal footer, params byte[] values) => this.Beside(footer, 0, out _, values);

            /// <summary>The data file holds page 1, 2, ... with these values.</summary>
            internal ForeignWal.Content Beside(HeaderJournal footer, uint redoSequence, out uint missing, params byte[] values)
            {
                var header = Header(OwnSalt, 0, redoSequence);
                var data = new MemoryStream();
                data.Write(header, 0, PAGE_SIZE);
                for (var i = 0; i < values.Length; i++) data.Write(Page((uint)i + 1, values[i]), 0, PAGE_SIZE);
                var before = Log.ToArray();
                var content = ForeignWal.Inspect(Log, data, new BufferSlice(header, 0, PAGE_SIZE), footer, out missing);
                Log.ToArray().Should().Equal(before);
                return content;
            }
        }

        private static readonly Lazy<byte[]> NewHeader = new Lazy<byte[]>(() =>
        {
            using var data = new MemoryStream();
            using var log = new MemoryStream();
            using (new LiteEngine(new EngineSettings { DataStream = data, LogStream = log })) { }
            return data.ToArray().Take(PAGE_SIZE).ToArray();
        });

        private static byte[] Header(byte[] salt, byte value, uint redoSequence = 0)
        {
            var bytes = (byte[])NewHeader.Value.Clone();
            var page = new BufferSlice(bytes, 0, PAGE_SIZE);
            Buffer.BlockCopy(salt, 0, bytes, WalChecksum.SaltPosition, salt.Length);
            page.Write(redoSequence, WalGeneration.RedoSequencePosition);
            page.Write((int)value, EnginePragmas.P_USER_VERSION);
            PageChecksum.Write(page);
            return bytes;
        }

        private static byte[] Page(uint id, byte value)
        {
            var bytes = new byte[PAGE_SIZE];
            var page = new BufferSlice(bytes, 0, PAGE_SIZE);
            page.Write(id, BasePage.P_PAGE_ID);
            page[BasePage.P_PAGE_TYPE] = (byte)PageType.Data;
            page[PAGE_SIZE - 1] = value;
            PageChecksum.Write(page);
            return bytes;
        }

        private const ForeignWal.Content Missing = ForeignWal.Content.MissingCommits, Obsoleted = ForeignWal.Content.Obsolete;

        [Fact]
        public void Only_the_newest_version_counts_in_an_intact_log()
        {
            var log = new Frames().Add(SaltA, 1, 1, 1).Add(SaltA, 2, 1, 2).Add(SaltA, 3, 1, 3);
            log.Beside(null, 3).Should().Be(Obsoleted);
            // The data file stopped at an older version that the log has too: a newer log beside an older copy.
            log.Beside(null, 2).Should().Be(Missing);
            log.Beside(null, 1).Should().Be(Missing);
        }

        [Fact]
        public void Only_the_newest_version_counts_in_a_damaged_log_without_a_footer()
        {
            var log = new Frames().Add(SaltA, 1, 1, 1).Add(SaltA, 2, 2, 9).Add(SaltA, 3, 1, 3).Tear(1);
            log.Beside(null, 3, 9).Should().Be(Obsoleted);
            log.Beside(null, 1, 9).Should().Be(Missing);
        }

        [Fact]
        public void Damage_without_a_footer_or_own_frames_hides_nothing()
        {
            // One torn frame and one difference: only a checkpoint that began could explain it.
            var log = new Frames().Add(SaltA, 1, 1, 1).Add(SaltA, 2, 2, 2).Tear(0);
            log.Beside(null, 0, 0).Should().Be(Missing);
            log.Beside(log.Footer(SaltB), 0, 0).Should().Be(Missing, "the footer is of another generation");
        }

        [Fact]
        public void Footer_or_own_frames_hide_as_many_pages_as_frames_are_torn()
        {
            foreach (var torn in new[] { 1, 2, 3 })
            foreach (var footer in new[] { true, false })
            {
                var log = new Frames();
                for (var i = 1u; i <= 6; i++) log.Add(SaltA, i, i, 1);
                if (!footer) log.Add(OwnSalt, 9, 9, 9);
                for (var i = 0; i < torn; i++) log.Tear(5 - i);
                // Pages 1 to 3 can differ; the torn ones are not known at all. An intact own frame counts as one more.
                var allowed = footer ? torn : torn + 1;
                var journal = footer ? log.Footer(SaltA) : null;
                for (var different = 0; different <= 3; different++)
                    log.Beside(journal, Enumerable.Range(0, 6).Select(i => (byte)(i < different ? 0 : 1)).ToArray())
                        .Should().Be(different <= allowed ? Obsoleted : Missing, "{0} pages differ and {1} frames are torn", different, torn);
            }
        }

        [Fact]
        public void Own_frames_in_a_log_with_the_footer_of_another_generation_hide_nothing()
        {
            var log = new Frames().Add(SaltA, 1, 1, 1).Add(OwnSalt, 9, 9, 9).Add(SaltB, 1, 2, 2);
            log.Beside(log.Footer(SaltB), 0, 2).Should().Be(Missing);
        }

        [Fact]
        public void Own_frame_after_foreign_commits_is_not_the_start_of_the_log()
        {
            var log = new Frames().Add(SaltA, 1, 1, 1).Add(SaltA, 1 + 1, 2, 1).Add(SaltA, 3, 3, 1).Add(OwnSalt, 1, 1, 1);
            log.Beside(null, 0, 0, 0).Should().Be(Missing);
            new Frames().Add(OwnSalt, 1, 1, 1).Add(SaltA, 1, 1, 7).Beside(null, 0).Should().Be(ForeignWal.Content.Ordinary);
        }

        [Fact]
        public void Every_generation_is_compared_with_its_own_transactions()
        {
            // The same page and transaction ID in both; the second generation has the higher sequence.
            var log = new Frames().Add(SaltA, 1, 1, 1).Add(SaltB, 5, 2, 2).Add(SaltB, 1, 1, 3);
            log.Beside(null, 3, 2).Should().Be(Missing, "generation A left version 1 of page 1");
            var copied = new Frames().Add(SaltA, 1, 1, 3).Add(SaltB, 5, 2, 2).Add(SaltB, 1, 1, 3);
            copied.Beside(null, 3, 2).Should().Be(Obsoleted);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Unconfirmed_pages_are_not_missing(bool damaged)
        {
            var log = new Frames().Add(SaltA, 1, 2, 2).Add(SaltA, 2, 2, 2).Add(SaltA, 3, 1, 7, confirmed: false);
            if (damaged) log.Tear(0);
            log.Beside(null, 1, 2).Should().Be(Obsoleted);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void The_last_write_of_a_page_in_its_transaction_counts(bool damaged)
        {
            var log = new Frames().Add(SaltA, 1, 2, 2).Add(SaltA, 2, 1, 7, confirmed: false).Add(SaltA, 2, 1, 8, confirmed: false).Add(SaltA, 2, 2, 2);
            if (damaged) log.Tear(0);
            log.Beside(null, 8, 2).Should().Be(Obsoleted);
            log.Beside(null, 7, 2).Should().Be(Missing);
        }

        [Fact]
        public void Previous_generation_is_own_only_while_the_header_names_it()
        {
            var log = new Frames().Add(WalGeneration.Predecessor(OwnSalt), 1, 1, 1);
            log.Beside(null, 1, out _, 0).Should().Be(ForeignWal.Content.Ordinary, "the header has a redo sequence");
            log.Beside(null, 0, out var missing, 0).Should().Be(Missing);
            missing.Should().Be(1);
        }

        [Fact]
        public void Footer_of_a_header_with_a_redo_sequence_covers_the_replayed_generation()
        {
            // A chain of the previous generation is replayed and then checkpointed with four syncs.
            var log = new Frames().Add(WalGeneration.Predecessor(SaltA), 1, 1, 1).Add(WalGeneration.Predecessor(SaltA), 2, 2, 1).Tear(0);
            var footer = log.Footer(SaltA, redoSequence: 2);
            log.Beside(footer, 1, 0).Should().Be(Obsoleted, "the torn frame can hide a newer version of page 2");
        }

        [Fact]
        public void Page_that_ends_the_data_file_is_compared()
        {
            var log = new Frames().Add(SaltA, 1, 2, 2);
            log.Beside(null, 1, 2).Should().Be(Obsoleted);
            log.Beside(null, 1).Should().Be(Missing, "page 2 is beyond the end");
        }

        [Fact]
        public void Every_byte_that_a_checkpoint_does_not_stamp_is_compared()
        {
            foreach (var pageID in new[] { 0u, 1u })
            {
                var log = new Frames().Add(SaltA, 1, pageID, 0);
                var header = Header(OwnSalt, 0);
                var page = pageID == 0 ? header : Page(1, 0);
                var ignored = Enumerable.Range(0, PAGE_SIZE).Where(i =>
                {
                    page[i] ^= 1;
                    var data = new MemoryStream();
                    data.Write(header, 0, PAGE_SIZE);
                    if (pageID == 1) data.Write(page, 0, PAGE_SIZE);
                    var content = ForeignWal.Inspect(log.Log, data, new BufferSlice(header, 0, PAGE_SIZE), null, out _);
                    page[i] ^= 1;
                    return content == Obsoleted;
                }).ToArray();
                // Transaction ID or checksum and the confirmation; in the header the format version, the salt
                // to the copy flag, the redo sequence to the coverage, the retirement root and the invalid mark.
                var expected = Enumerable.Range(14, 5);
                if (pageID == 0) expected = expected.Concat(new[] { 59 }).Concat(Enumerable.Range(109, 21))
                    .Concat(Enumerable.Range(156, 9)).Concat(Enumerable.Range(168, 20)).Concat(new[] { 191 });
                ignored.Should().Equal(expected);
            }
        }

        [Fact]
        public void Transaction_ID_that_comes_again_does_not_bring_back_its_old_pages()
        {
            var log = new Frames().Add(SaltA, 1, 1, 1).Add(SaltA, 2, 1, 2).Add(SaltA, 1, 2, 3);
            log.Beside(null, 2, 3).Should().Be(Obsoleted);
        }

        [Fact]
        public void Damaged_is_a_page_with_a_wrong_checksum_or_none()
        {
            var data = new MemoryStream();
            data.Write(Header(OwnSalt, 0), 0, PAGE_SIZE);
            data.Write(Page(1, 1), 0, PAGE_SIZE);
            var damaged = Page(2, 1);
            damaged[4000] ^= 1;
            data.Write(damaged, 0, PAGE_SIZE);
            var legacy = Page(3, 1);
            legacy[BasePage.P_PAGE_FORMAT] = PageChecksum.Legacy;
            data.Write(legacy, 0, PAGE_SIZE);
            Enumerable.Range(1, 4).Select(x => ForeignWal.IsDamaged(data, (uint)x)).Should().Equal(false, true, false, true);
        }

        private static byte[] LegacyPage(bool confirmed, Action<BufferSlice> change = null)
        {
            var bytes = Page(1, 1);
            var page = new BufferSlice(bytes, 0, PAGE_SIZE);
            page[BasePage.P_PAGE_FORMAT] = PageChecksum.Legacy;
            page.Write(5u, BasePage.P_TRANSACTION_ID);
            page.Write(confirmed, BasePage.P_IS_CONFIRMED);
            page.Write((ushort)PAGE_HEADER_SIZE, BasePage.P_NEXT_FREE_POSITION);
            change?.Invoke(page);
            return bytes;
        }

        private static bool Unreadable(params byte[][] parts)
        {
            var bytes = parts.SelectMany(x => x).ToArray();
            using var log = new MemoryStream(bytes);
            return ForeignWal.HoldsUnreadableCommits(log);
        }

        [Fact]
        public void Only_pages_of_a_released_engine_count_as_its_commits()
        {
            var open = LegacyPage(false);
            Unreadable(LegacyPage(true)).Should().BeTrue();
            Unreadable(open, LegacyPage(true)).Should().BeTrue();
            Unreadable(open, open).Should().BeFalse();
            Unreadable(open, LegacyPage(true, x => x[BasePage.P_PAGE_FORMAT] = PageChecksum.Checksummed)).Should().BeFalse("a page of this engine");
            Unreadable(open, LegacyPage(true, x => x[BasePage.P_PAGE_TYPE] = 99)).Should().BeFalse("no page of any engine");
            Unreadable(open, LegacyPage(true, x => x.Write(0u, BasePage.P_TRANSACTION_ID))).Should().BeFalse("no transaction wrote it");
            // Page 1 without content looks like the preamble of an encrypted log, which is the first page only.
            var blank = new byte[PAGE_SIZE];
            blank[0] = 1;
            blank[BasePage.P_PAGE_TYPE] = (byte)PageType.Empty;
            HeaderJournal.HasEncryptedPreamble(blank).Should().BeTrue();
            new BufferSlice(blank, 0, PAGE_SIZE).Write(1u, BasePage.P_TRANSACTION_ID);
            Unreadable(open, blank).Should().BeFalse();
        }

        [Fact]
        public void Torn_first_frame_over_a_released_log_is_no_commit_of_it()
        {
            // The page of the first frame did not reach the disk, its trailer did.
            var trailer = new Frames().Add(OwnSalt, 1, 1, 1).Log.ToArray().Skip(PAGE_SIZE).ToArray();
            Unreadable(LegacyPage(true), trailer).Should().BeFalse("the log is exactly one frame");
            Unreadable(LegacyPage(true), trailer, new byte[PAGE_SIZE]).Should().BeFalse();
        }

        [Fact]
        public void Half_of_a_footer_is_recognized_only_where_it_belongs()
        {
            var frames = new Frames().Add(SaltA, 1, 1, 1);
            frames.Footer(SaltA);
            var bytes = frames.Log.ToArray();
            int copy = bytes.Length - HeaderJournal.Size, descriptor = bytes.Length - PAGE_SIZE;
            bool Ends(Action<byte[]> change, int prefix = 0)
            {
                var changed = new byte[prefix].Concat(bytes).ToArray();
                change(changed);
                using var log = new MemoryStream(changed);
                return HeaderJournal.FindFooter(log) == copy + prefix;
            }
            Ends(x => { }).Should().BeTrue();
            HeaderJournal.FindFooter(new MemoryStream(bytes.Concat(new byte[3 * PAGE_SIZE + 512]).ToArray())).Should().Be(copy, "a longer log went over it");
            HeaderJournal.FindFooter(new MemoryStream(bytes, 0, copy)).Should().BeNull();
            Ends(x => Array.Clear(x, copy, PAGE_SIZE)).Should().BeTrue("the descriptor names its position");
            Ends(x => Array.Clear(x, descriptor, PAGE_SIZE)).Should().BeTrue("the copy of the header has its checksum");
            Ends(x => { x[copy + 4000] ^= 1; Array.Clear(x, descriptor, PAGE_SIZE); }).Should().BeFalse();
            Ends(x => { x[copy + 4000] ^= 1; x[descriptor + 132] ^= 1; }).Should().BeFalse("no magic");
            Ends(x => Array.Clear(x, PAGE_SIZE + copy, PAGE_SIZE), PAGE_SIZE).Should().BeFalse("the descriptor names another position");
            Ends(x =>
            {
                Buffer.BlockCopy(Page(1, 1), 0, x, copy, PAGE_SIZE);
                Array.Clear(x, descriptor, PAGE_SIZE);
            }).Should().BeFalse("an ordinary page with a valid checksum is no header");
        }

        [Fact]
        public void Preamble_is_recognized_by_its_mark_and_its_empty_rest()
        {
            var preamble = Crash("wal-secret", 1).Wal.Take(PAGE_SIZE).ToArray();
            HeaderJournal.HasEncryptedPreamble(preamble).Should().BeTrue();
            foreach (var i in new[] { 0, 17, PAGE_SIZE - 1 })
            {
                preamble[i] ^= 2;
                HeaderJournal.HasEncryptedPreamble(preamble).Should().BeFalse("byte {0} differs", i);
                preamble[i] ^= 2;
            }
            HeaderJournal.HasEncryptedPreamble(new byte[PAGE_SIZE]).Should().BeFalse();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void One_page_log_has_no_content_if_it_is_a_preamble(bool stream)
        {
            var preamble = Crash("wal-secret", 1).Wal.Take(PAGE_SIZE).ToArray();
            var page = LegacyPage(true);
            using var file = new Pair("wal-secret");
            foreach (var bytes in new[] { preamble, page })
            {
                file.Install(null, bytes);
                using var log = new MemoryStream(bytes) { Position = 7 };
                IStreamFactory factory = stream
                    ? (IStreamFactory)new StreamFactory(log, "wal-secret", isLog: true)
                    : new FileStreamFactory(file.LogName, "wal-secret", false, false, isLog: true);
                factory.GetLength().Should().Be(bytes == preamble ? 0 : PAGE_SIZE);
                log.Position.Should().Be(7);
            }
        }

        [Fact]
        public void Header_that_tore_at_publication_is_repaired_beside_its_own_log()
        {
            using var data = new RecordingStream();
            using var log = new RecordingStream();
            using var engine = new LiteEngine(Settings(data, log, null, 4));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            Write(db, 0);
            db.Checkpoint();
            Write(db, 5);
            db.UserVersion = 42;
            var images = Record(data, log, () => db.Checkpoint());
            var last = images.First(x => Obsolete(x, null, data.ToArray()));
            var before = images[images.IndexOf(last) - 1];
            using var files = new Pair(null);
            // The salt of the new header is written, the commit in it is not.
            var torn = (byte[])before.Data.Clone();
            Buffer.BlockCopy(last.Data, 0, torn, 0, 128);
            foreach (var (position, length) in new[] { (EnginePragmas.P_USER_VERSION, 4), (0, 0) })
            {
                Array.Clear(torn, position, length);
                files.Install(torn, before.Wal);
                files.Values("read-only").Should().Equal(Final);
                files.AssertUnchanged();
                using var again = files.Database("direct");
                again.UserVersion.Should().Be(42);
                again.GetCollection("docs").FindById(1)["value"].AsInt32.Should().Be(5);
            }
        }

        [Fact]
        public void Every_beginning_of_the_records_of_a_finished_conversion_is_cut()
        {
            var plain = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db");
            using var data = new RecordingStream(plain);
            using var log = new RecordingStream();
            var images = Record(data, log, () => new LiteEngine(Settings(data, log, null, 4)).Dispose());
            var published = images.First(x => x.Data[HeaderPage.P_FILE_VERSION] >= HeaderPage.CHECKSUM_FILE_VERSION && x.Wal.Length > 0);
            var pages = published.Wal.Length / PAGE_SIZE;
            pages.Should().BeGreaterThan(2);
            using var files = new Pair(null);
            var other = Crash(null, 2, checkpoint: true).Data;
            // Intent only, then the redo, the preparation, and the confirmation.
            for (var length = 1; length <= pages; length++)
            {
                var records = published.Wal.Take(length * PAGE_SIZE).ToArray();
                files.Install(published.Data, records);
                files.Open("direct").Should().BeNull("{0} of {1} pages of the records are left", length, pages);
                // This database keeps its log on close (CHECKPOINT = 0).
                files.AssertNoExtraFiles(logAllowed: true);
                files.Open("direct").Should().BeNull();
                files.Install(other, records);
                files.RefusesTwice("direct");
            }
        }

        // Two collections; superseded versions of the second one were reclaimed under a reader and are blank.
        private static (byte[] Old, byte[] Final, byte[] Wal) ReclaimedSlots()
        {
            using var data = new RecordingStream();
            using var log = new RecordingStream();
            using var engine = new LiteEngine(Settings(data, log, null, 4));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            void Put(string name, int value) => db.GetCollection(name).Upsert(new BsonDocument { ["_id"] = 1, ["value"] = value });
            db.CheckpointSize = 0;
            Put("a", 0);
            Put("b", 0);
            db.Checkpoint();
            var old = data.ToArray();
            db.BeginTrans();
            Put("a", 1);
            Put("b", 1);
            db.Commit();
            Put("b", 2);
            using (var reader = db.GetCollection("b").FindAll().GetEnumerator())
            {
                reader.MoveNext().Should().BeTrue();
                Task.Run(() => { for (var value = 3; value <= 8; value++) { Put("b", value); db.Checkpoint(); } }).GetAwaiter().GetResult();
            }
            new BufferSlice(data.ToArray(), 0, PAGE_SIZE).ReadInt64(WalRetirement.RootPosition).Should().NotBe(0, "slots were reclaimed");
            var images = Record(data, log, () => db.Checkpoint());
            var final = data.ToArray();
            return (old, final, images.Last(x => Obsolete(x, null, final)).Wal);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Reclaimed_slots_hide_no_missing_page_also_when_one_is_torn(bool garbage)
        {
            var (old, final, wal) = ReclaimedSlots();
            var frames = (wal.Length - HeaderJournal.Size) / WalChecksum.FrameSize;
            if (garbage)
            {
                // The start of a write into a reclaimed slot. The witnesses still prove every transaction.
                var blank = Enumerable.Range(0, frames).Where(x => wal.Skip(x * WalChecksum.FrameSize).Take(WalChecksum.FrameSize).All(b => b == 0)).ToArray();
                if (blank.Length == 0) throw new InvalidOperationException("no blank slot");
                wal[blank[0] * WalChecksum.FrameSize + 400] = 1;
            }
            using var files = new Pair(null);
            var changed = Enumerable.Range(0, frames).Where(x => WalChecksum.IsFrame(wal.Skip(x * WalChecksum.FrameSize).Take(WalChecksum.FrameSize).ToArray(), (long)x * PAGE_SIZE))
                .Select(x => BitConverter.ToInt32(wal, x * WalChecksum.FrameSize)).Distinct()
                .Where(x => x != 0 && !old.Skip(x * PAGE_SIZE).Take(PAGE_SIZE).SequenceEqual(final.Skip(x * PAGE_SIZE).Take(PAGE_SIZE))).ToArray();
            changed.Length.Should().BeGreaterThan(1);
            foreach (var page in changed)
            {
                var data = (byte[])final.Clone();
                Buffer.BlockCopy(old, page * PAGE_SIZE, data, page * PAGE_SIZE, PAGE_SIZE);
                files.Install(data, wal);
                files.Open("direct").Should().BeOfType<LiteException>("page {0} is older than the log", page).Which.ErrorCode.Should().Be(LiteException.INVALID_DATABASE);
                files.AssertUnchanged();
            }
        }
    }
}
