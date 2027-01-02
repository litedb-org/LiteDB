using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    // Where a footer ends and the frames around it begin, and the length of a log that is hardly one.
    public partial class ForeignWal_Tests
    {
        /// <summary>A log of frames with the bytes that identify a footer at this position. They damage the frames that they hit.</summary>
        private static Frames WithFooterBytes(int frames, long position)
        {
            const long FooterMagic = 0x314C4E524A42444C;
            var log = new Frames();
            for (var i = 1u; i <= frames; i++) log.Add(SaltA, i, i, 1);
            BitConverter.GetBytes(FooterMagic).CopyTo(log.Log.GetBuffer(), (int)position + PAGE_SIZE + 132);
            BitConverter.GetBytes(position).CopyTo(log.Log.GetBuffer(), (int)position + PAGE_SIZE + 140);
            return log;
        }

        /// <summary>A log of the next generation, of so many frames, that went on behind the footer of the last checkpoint.</summary>
        private static byte[] AroundFooter(int before, int frames, out int position)
        {
            var old = new Frames();
            for (var i = 1u; i <= before; i++) old.Add(SaltA, i, i, 1);
            old.Footer(SaltA);
            var next = new Frames();
            for (var i = 1u; i <= frames; i++) next.Add(OwnSalt, i, i, 2);
            position = (int)old.Log.Length - HeaderJournal.Size;
            var bytes = next.Log.ToArray();
            Buffer.BlockCopy(old.Log.ToArray(), position, bytes, position, HeaderJournal.Size);
            return bytes;
        }

        [Fact]
        public void Every_intact_frame_in_its_place_shows_that_bytes_are_no_footer()
        {
            // Frames 23, 24 and 25 share the place of the footer; its bytes are in frame 24. The log ends with frame 25.
            const int position = 24 * PAGE_SIZE;
            HeaderJournal.FindFooter(WithFooterBytes(26, position).Tear(25).Log).Should().BeNull("frame 23 is intact");
            HeaderJournal.FindFooter(WithFooterBytes(26, position).Tear(23).Log).Should().BeNull("frame 25 is intact");
            HeaderJournal.FindFooter(WithFooterBytes(26, position).Tear(23).Tear(25).Log).Should().Be(position, "nothing tells it from a footer");
        }

        [Fact]
        public void Footer_bytes_in_a_damaged_frame_do_not_hide_the_commits_after_it()
        {
            var log = WithFooterBytes(40, 24 * PAGE_SIZE);
            log.Beside(null, Enumerable.Range(1, 40).Select(x => (byte)(x <= 24 ? 1 : 0)).ToArray()).Should().Be(Missing);
        }

        [Theory]
        [InlineData(3, 10)]
        // The first frame behind this footer begins where the footer ends.
        [InlineData(126, 131)]
        public void Intact_frame_directly_behind_a_footer_does_not_hide_it(int before, int frames)
        {
            var bytes = AroundFooter(before, frames, out var position);
            var behind = (position + HeaderJournal.Size + WalChecksum.FrameSize - 1) / WalChecksum.FrameSize;
            (behind * WalChecksum.FrameSize == position + HeaderJournal.Size).Should().Be(before == 126);
            var frame = bytes.Skip(behind * WalChecksum.FrameSize).Take(WalChecksum.FrameSize).ToArray();
            WalChecksum.IsFrame(frame, (long)behind * PAGE_SIZE).Should().BeTrue();
            HeaderJournal.FindFooter(new MemoryStream(bytes)).Should().Be(position);
        }

        [Fact]
        public void Footer_before_bytes_that_only_look_like_one_is_found()
        {
            var bytes = AroundFooter(3, 40, out var position);
            Buffer.BlockCopy(WithFooterBytes(40, 24 * PAGE_SIZE).Log.ToArray(), 25 * PAGE_SIZE + 132, bytes, 25 * PAGE_SIZE + 132, 16);
            HeaderJournal.FindFooter(new MemoryStream(bytes)).Should().Be(position);
        }

        [Fact]
        public void Trailer_of_a_torn_frame_in_a_footer_does_not_hide_it()
        {
            // The page of frame 4 did not arrive, its trailer did, into the empty part of the descriptor.
            var bytes = AroundFooter(3, 10, out var position);
            var next = new Frames();
            for (var i = 1u; i <= 10; i++) next.Add(OwnSalt, i, i, 2);
            const int start = 4 * WalChecksum.FrameSize + PAGE_SIZE;
            start.Should().BeGreaterThan(position + PAGE_SIZE);
            Buffer.BlockCopy(next.Log.ToArray(), start, bytes, start, WalChecksum.MetadataSize);
            var trailer = new BufferSlice(bytes, start, WalChecksum.MetadataSize);
            WalChecksum.IsTrailer(trailer, 4 * PAGE_SIZE).Should().BeTrue();
            HeaderJournal.FindFooter(new MemoryStream(bytes)).Should().Be(position);
        }

        [Theory]
        [InlineData(PAGE_SIZE, true)]
        [InlineData(PAGE_SIZE + 1, true)]
        [InlineData(WalChecksum.FrameSize, true)]
        [InlineData(2 * PAGE_SIZE - 1, true)]
        // From two pages on the length is not looked at twice.
        [InlineData(2 * PAGE_SIZE, false)]
        [InlineData(5 * PAGE_SIZE, false)]
        public void Length_of_a_short_log_depends_on_its_first_page(int length, bool looked)
        {
            using var files = new Pair("wal-secret");
            foreach (var plain in new[] { true, false })
            {
                var wal = Crash(plain ? null : "wal-secret", 1).Wal.Take(length).ToArray();
                files.Install(null, wal);
                using var log = new MemoryStream(wal);
                foreach (var factory in new IStreamFactory[]
                {
                    new StreamFactory(log, "wal-secret", isLog: true),
                    new FileStreamFactory(files.LogName, "wal-secret", false, false, isLog: true)
                })
                    factory.GetLength().Should().Be(plain && looked ? length : length - PAGE_SIZE);
            }
        }

        [Fact]
        public void First_page_is_looked_at_only_in_a_log()
        {
            var page = Crash(null, 2, true).Data.Take(PAGE_SIZE).ToArray();
            using var files = new Pair("wal-secret");
            files.Install(page, new byte[0]);
            using var data = new MemoryStream(page);
            foreach (var factory in new IStreamFactory[]
                { new StreamFactory(data, "wal-secret"), new FileStreamFactory(files.Filename, "wal-secret", false, false) })
                factory.GetLength().Should().Be(0);
            files.Open("direct").Should().BeAssignableTo<LiteException>();
            files.AssertUnchanged();
        }

        [Theory]
        [InlineData("direct")]
        [InlineData("read-only")]
        public void Log_with_another_password_is_not_called_plain(string connection)
        {
            using var files = new Pair("wal-secret");
            files.Install(Crash("wal-secret", 2, true).Data, Crash("other-secret", 1).Wal);
            for (var i = 0; i < 2; i++)
            {
                var error = files.Open(connection).Should().BeAssignableTo<LiteException>().Subject;
                error.ErrorCode.Should().Be(LiteException.INVALID_PASSWORD);
                error.Message.Should().NotContain("not encrypted");
                files.AssertUnchanged();
            }
        }

        [Fact]
        public void Advice_to_rebuild_says_how_much_it_can_lose()
        {
            var image = CheckpointImages(null, 4, out var final).Last(x => Obsolete(x, null, x.Data));
            using var files = new Pair(null);
            files.Install(final.Take(4 * PAGE_SIZE).ToArray(), image.Wal);
            files.Open("direct").Message.Should().Contain("loses what was on every damaged or missing page").And.Contain("this can be everything");
        }
    }
}
