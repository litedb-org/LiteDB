using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    // Logs of released engines that must not be taken for something else.
    public partial class ForeignWal_Tests
    {
        /// <summary>
        /// A 5.x log of six pages. The last one, a confirmed data page, holds the bytes that identify the trailer
        /// of the fifth frame of a log of this engine, where a document can have them (5.x pages have no checksum).
        /// </summary>
        private static byte[] ReleasedLog(bool lookalike)
        {
            const int frame = 4;
            var log = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain-log.db");
            var data = log.Take(PAGE_SIZE).ToArray();
            for (var i = 2; i < frame + 2; i++)
            {
                var page = new BufferSlice(data, 0, PAGE_SIZE);
                page.Write((uint)i, BasePage.P_TRANSACTION_ID);
                page.Write(true, BasePage.P_IS_CONFIRMED);
                log = log.Concat(data).ToArray();
            }
            if (!lookalike) return log;
            var frames = new Frames();
            for (var i = 0u; i <= frame; i++) frames.Add(OwnSalt, i + 1, 1, 1);
            var trailer = frame * WalChecksum.FrameSize + PAGE_SIZE;
            Buffer.BlockCopy(frames.Log.ToArray(), trailer, log, trailer, WalChecksum.TrailerIdentityBytes);
            return log;
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void Content_that_looks_like_a_trailer_does_not_cost_a_released_log(bool lookalike, bool orphan)
        {
            using var files = new Pair(null);
            files.Install(orphan ? null : Crash(null, 2, true).Data, ReleasedLog(lookalike));
            files.RefusesTwice("direct");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Content_that_looks_like_a_trailer_does_not_stop_the_own_data_file(bool lookalike)
        {
            using var files = new Pair(null);
            files.Install(ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db"), ReleasedLog(lookalike));
            files.Open("read-only").Should().BeNull();
        }
    }
}
