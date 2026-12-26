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
    // Frames of the data file's own generation inside a log of another one, and the budget that they give.
    public partial class ForeignWal_Tests
    {
        [Fact]
        public void Own_frame_behind_the_commits_of_another_file_does_not_excuse_them()
        {
            var own = Crash(null, 1);
            // The other file's transaction is complete before the last frame, by commits of one frame.
            using var files = new Pair(null);
            byte[] longer, mixed;
            var other = Crash(null, 2);
            files.Install(other.Data, other.Wal);
            using (var db = files.Database("direct"))
            {
                db.CheckpointSize = 0;
                db.UserVersion = 5;
                db.UserVersion = 6;
                longer = Pair.Read(files.LogName);
            }
            // An own log of the same length, so that its last frame has the right position.
            files.Install(own.Data, own.Wal);
            using (var db = files.Database("direct"))
            {
                db.CheckpointSize = 0;
                db.UserVersion = 5;
                db.UserVersion = 6;
                mixed = Pair.Read(files.LogName);
            }
            mixed.Length.Should().Be(longer.Length);
            var last = mixed.Length / WalChecksum.FrameSize - 1;
            Buffer.BlockCopy(longer, 0, mixed, 0, last * WalChecksum.FrameSize);
            files.Install(own.Data, mixed);
            files.RefusesTwice("direct");
        }

        // The state of a data file, an obsolete log without its footer, and the frames of the next generation.
        private static (byte[] Final, byte[] Stale, byte[] Next) NextGeneration(int syncs = 4)
        {
            using var data = new RecordingStream();
            using var log = new RecordingStream();
            using var engine = new LiteEngine(Settings(data, log, null, syncs));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            Write(db, 0);
            db.Checkpoint();
            for (var value = 1; value <= 5; value++) Write(db, value);
            var images = Record(data, log, () => db.Checkpoint());
            var final = data.ToArray();
            var stale = images.Last(x => Obsolete(x, null, final)).Wal;
            for (var value = 7; value <= 13; value++) Write(db, value);
            return (final, stale.Take((stale.Length - HeaderJournal.Size) / WalChecksum.FrameSize * WalChecksum.FrameSize).ToArray(), log.ToArray());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void One_frame_of_the_next_commit_in_an_obsolete_log_without_a_footer_is_cut(bool whole)
        {
            var (final, stale, next) = NextGeneration();
            using var files = new Pair(null);
            for (var frame = whole ? 1 : 0; frame < stale.Length / WalChecksum.FrameSize; frame++)
            {
                var torn = (byte[])stale.Clone();
                // Whole, or its trailer only: the page before it is still the old one.
                var start = frame * WalChecksum.FrameSize + (whole ? 0 : PAGE_SIZE);
                Buffer.BlockCopy(next, start, torn, start, whole ? WalChecksum.FrameSize : WalChecksum.MetadataSize);
                files.Install(final, torn);
                files.Values("direct").Should().Equal(Final, "frame {0} was copied before", frame);
            }
        }

        [Fact]
        public void More_differences_than_torn_frames_are_refused()
        {
            // One torn frame can hide one page; the older copy differs in all of them.
            var images = CheckpointImages(null, 4, out var final, out var old);
            var stale = images.Last(x => Obsolete(x, null, final)).Wal;
            var pages = Enumerable.Range(0, (stale.Length - HeaderJournal.Size) / WalChecksum.FrameSize)
                .Select(x => BitConverter.ToUInt32(stale, x * WalChecksum.FrameSize)).Where(x => x != 0).Distinct()
                .Where(x => !old.Skip((int)x * PAGE_SIZE).Take(PAGE_SIZE).SequenceEqual(final.Skip((int)x * PAGE_SIZE).Take(PAGE_SIZE))).ToArray();
            pages.Length.Should().BeGreaterThan(2);
            using var files = new Pair(null);
            for (var stalePages = 1; stalePages <= 3; stalePages++)
            for (var torn = 0; torn <= 3; torn++)
            {
                // The data file misses the newest version of so many pages, and so many old frames are torn.
                var data = (byte[])final.Clone();
                foreach (var page in pages.Take(stalePages)) Buffer.BlockCopy(old, (int)page * PAGE_SIZE, data, (int)page * PAGE_SIZE, PAGE_SIZE);
                var wal = stale;
                for (var frame = 0; frame < torn; frame++) wal = Damage(wal, null, frame);
                files.Install(data, wal);
                if (torn < stalePages) files.RefusesTwice("direct");
                else files.Open("direct").Should().BeNull("{0} of {1} torn frames can hide the newest versions", stalePages, torn);
            }
        }

#if TESTING
        [Theory]
        [MemberData(nameof(Passwords))]
        public void Comparison_of_an_obsolete_log_opens_the_files_no_more_often(string password)
        {
            var obsolete = CheckpointImages(password, 4, out var final).Last(x => Obsolete(x, password, final));
            using var files = new Pair(password);
            int Opens(byte[] wal)
            {
                files.Install(final, wal);
                var opens = 0;
                FileStreamFactory.AroundOpen = (name, access, share, stream) => { if (stream != null && name == files.Filename) opens++; };
                try
                {
                    using var engine = new LiteEngine(new EngineSettings { Filename = files.Filename, Password = password, ReadOnly = true });
                    return opens;
                }
                finally { FileStreamFactory.AroundOpen = null; }
            }
            // With its footer, and without: the two places that compare.
            var bare = obsolete.Wal.Take(obsolete.Wal.Length - HeaderJournal.Size).ToArray();
            var expected = Opens(new byte[0]);
            expected.Should().BeGreaterThan(0, "the hook sees the opens of this file");
            Opens(obsolete.Wal).Should().Be(expected);
            Opens(bare).Should().Be(expected);
        }
#endif
    }
}
