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
    // Crashes and damage: what is obsolete is cut, what is the only copy is kept.
    public partial class ForeignWal_Tests
    {
        [Theory]
        [InlineData(null, 4)]
        [InlineData("wal-secret", 4)]
        [InlineData(null, 2)]
        [InlineData("wal-secret", 2)]
        public void Crash_at_every_step_of_a_checkpoint_and_of_the_next_open_recovers(string password, int syncs)
        {
            var images = CheckpointImages(password, syncs, out var final);
            images.Should().Contain(x => Obsolete(x, password, final), "the window between publication and truncation is covered");
            foreach (var image in images)
            {
                using var files = new Pair(password);
                files.Install(image.Data, image.Wal);
                files.Values("read-only").Should().Equal(Enumerable.Repeat(5, Documents));
                files.AssertUnchanged();

                // The recovery itself dies at each of its writes, and is repeated from there.
                foreach (var second in OpenImages(image, password, syncs))
                {
                    files.Install(second.Data, second.Wal);
                    files.Values("direct").Should().Equal(Enumerable.Repeat(5, Documents));
                    files.Values("direct").Should().Equal(Enumerable.Repeat(5, Documents));
                    // This database keeps its log on close (CHECKPOINT = 0); nothing else may appear.
                    files.AssertNoExtraFiles(logAllowed: true);
                }
            }
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void New_commits_over_an_obsolete_log_with_its_footer_survive(string password)
        {
            // Power loss that kept the old end of the log although it was truncated: new frames first, stale ones after.
            var obsolete = CheckpointImages(password, 4, out var final).Last(x => Obsolete(x, password, final));
            using var files = new Pair(password);
            files.Install(final, new byte[0]);
            byte[] data, wal;
            using (var db = files.Database("direct"))
            {
                db.CheckpointSize = 0;
                db.UserVersion = 9;
                data = Pair.Read(files.Filename);
                wal = Pair.Read(files.LogName);
            }
            var preamble = Preamble(password);
            var stale = ConvertedWalFiles.Plaintext(obsolete.Wal, password);
            var fresh = ConvertedWalFiles.Plaintext(wal, password);
            Buffer.BlockCopy(fresh, 0, stale, 0, WalChecksum.FrameSize);
            var mixed = ConvertedWalFiles.Rewrite(obsolete.Wal, password, bytes => Buffer.BlockCopy(stale, 0, bytes, 0, stale.Length));
            files.Install(data, mixed);
            using (var db = files.Database("direct")) db.UserVersion.Should().Be(9);
            files.Values("direct").Should().Equal(Enumerable.Repeat(5, Documents));
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Log_of_an_interrupted_checkpoint_beside_an_older_copy_is_kept(string password)
        {
            // The footer has the creation time of the older copy, so only the content tells them apart.
            var images = CheckpointImages(password, 4, out _, out var old);
            var withFooter = images.Last(x => x.Wal.Length > Preamble(password)).Wal;
            using var files = new Pair(password);
            files.Install(old, withFooter);
            files.RefusesTwice("direct");
            files.RefusesTwice("read-only");
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData(null, true)]
        [InlineData("wal-secret", false)]
        [InlineData("wal-secret", true)]
        public void Damage_does_not_make_a_foreign_log_disposable(string password, bool footer)
        {
            var images = CheckpointImages(password, 4, out _, out var old);
            var wal = footer ? images.Last(x => x.Wal.Length > Preamble(password)).Wal : images[0].Wal;
            using var files = new Pair(password);
            // The last commit stays whole; the damage is before it.
            foreach (var frame in new[] { 0, 1 })
            {
                files.Install(old, Damage(wal, password, frame));
                files.RefusesTwice("direct");
            }
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Damage_does_not_make_an_obsolete_log_foreign(string password)
        {
            var image = CheckpointImages(password, 4, out var final).Last(x => Obsolete(x, password, x.Data));
            image.Data.Should().Equal(final);
            using var files = new Pair(password);
            var frames = (image.Wal.Length - Preamble(password) - HeaderJournal.Size) / WalChecksum.FrameSize;
            for (var frame = 0; frame < frames; frame++)
            {
                files.Install(final, Damage(image.Wal, password, frame));
                files.Values("direct").Should().Equal(Enumerable.Repeat(5, Documents), "frame {0} was copied before", frame);
            }
        }

        [Theory]
        [InlineData(null, 16)]
        [InlineData(null, 512)]
        [InlineData(null, 8192)]
        [InlineData("wal-secret", 16)]
        [InlineData("wal-secret", 512)]
        public void Torn_first_commit_over_an_obsolete_log_is_still_cut(string password, int written)
        {
            var image = CheckpointImages(password, 4, out var final).Last(x => Obsolete(x, password, x.Data));
            using var files = new Pair(password);
            for (var frame = 0; frame < 4; frame++)
            {
                var wal = ConvertedWalFiles.Rewrite(image.Wal, password, bytes =>
                    { for (var i = 0; i < written; i++) bytes[frame * WalChecksum.FrameSize + i] = (byte)(i * 31 + 7); });
                files.Install(final, wal);
                files.Values("direct").Should().Equal(Enumerable.Repeat(5, Documents));
            }
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Crash_at_every_step_after_slots_were_reclaimed_under_a_reader_recovers(string password)
        {
            using var data = new RecordingStream();
            using var log = new RecordingStream();
            using var engine = new LiteEngine(Settings(data, log, password, 4));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            Write(db, 0);
            db.Checkpoint();
            Write(db, 1);
            using (var reader = db.GetCollection("docs").FindAll().GetEnumerator())
            {
                reader.MoveNext().Should().BeTrue();
                System.Threading.Tasks.Task.Run(() =>
                {
                    for (var value = 2; value <= 5; value++) { Write(db, value); db.Checkpoint(); }
                }).GetAwaiter().GetResult();
            }
            var images = Record(data, log, () => db.Checkpoint());
            var header = new BufferSlice(ConvertedWalFiles.Plaintext(images[0].Data, password), 0, PAGE_SIZE);
            header.ReadInt64(WalRetirement.RootPosition).Should().NotBe(0, "slots were reclaimed");
            var final = data.ToArray();
            images.Should().Contain(x => Obsolete(x, password, final));
            foreach (var image in images)
            {
                using var files = new Pair(password);
                files.Install(image.Data, image.Wal);
                files.Values("direct").Should().Equal(Enumerable.Repeat(5, Documents));
            }
        }
    }
}
