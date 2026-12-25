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
    // Page 0 of the log and of the data file differ in what a checkpoint stamps itself, and only there.
    public partial class ForeignWal_Tests
    {
        private static readonly int[] Final = Enumerable.Repeat(5, Documents).ToArray();

        private static void RecoversEveryImage(List<(byte[] Data, byte[] Wal)> images, string password, byte[] final, int? userVersion = null)
        {
            images.Should().Contain(x => Obsolete(x, password, final), "the window between publication and truncation is covered");
            foreach (var image in images)
            {
                using var files = new Pair(password);
                files.Install(image.Data, image.Wal);
                files.Values("direct").Should().Equal(Final);
                if (userVersion == null) continue;
                using var db = files.Database("direct");
                db.UserVersion.Should().Be(userVersion.Value);
            }
        }

        [Theory]
        [InlineData(null, 4)]
        [InlineData("wal-secret", 4)]
        [InlineData(null, 2)]
        [InlineData(null, 1)]
        public void Obsolete_log_with_header_commits_is_cut(string password, int syncs)
        {
            using var data = new RecordingStream();
            using var log = new RecordingStream();
            using var engine = new LiteEngine(Settings(data, log, password, syncs));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            Write(db, 0);
            db.Checkpoint();
            Write(db, 0);
            db.Checkpoint();
            Write(db, 5);
            db.GetCollection("second").Insert(Enumerable.Range(1, 100).Select(i => new BsonDocument { ["_id"] = i, ["p"] = new string('y', 900) }));
            db.UserVersion = 42;
            RecoversEveryImage(Record(data, log, () => db.Checkpoint()), password, data.ToArray(), 42);
        }

        [Theory]
        [InlineData(2)]
        [InlineData(1)]
        public void Header_commit_after_reopening_a_file_with_a_redo_sequence(int first)
        {
            byte[] start;
            using (var data = new RecordingStream())
            using (var log = new RecordingStream())
            using (var engine = new LiteEngine(Settings(data, log, null, first)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                Write(db, 0);
                db.Checkpoint();
                Write(db, 1);
                db.Checkpoint();
                start = data.ToArray();
            }
            WalGeneration.RedoSequence(new BufferSlice(start, 0, PAGE_SIZE)).Should().NotBe(0);
            CheckpointAfterReopening(start, new byte[0]);
        }

        [Fact]
        public void Header_commit_after_reopening_a_file_with_a_retirement_root()
        {
            var (start, wal) = Reclaimed(null, out _);
            new BufferSlice(start, 0, PAGE_SIZE).ReadInt64(WalRetirement.RootPosition).Should().NotBe(0);
            CheckpointAfterReopening(start, wal);
        }

        [Fact]
        public void Checkpoint_of_a_converted_file_with_mixed_coverage() =>
            CheckpointAfterReopening(ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db"), new byte[0]);

        private static void CheckpointAfterReopening(byte[] start, byte[] wal)
        {
            using var data = new RecordingStream(start);
            using var log = new RecordingStream(wal);
            using var engine = new LiteEngine(Settings(data, log, null, 4));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            db.UserVersion = 42;
            Write(db, 5);
            RecoversEveryImage(Record(data, log, () => db.Checkpoint()), null, data.ToArray(), 42);
        }

        [Fact]
        public void Data_file_marked_as_invalid_beside_its_obsolete_log_opens()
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
            var final = data.ToArray();
            var wal = images.Last(x => Obsolete(x, null, final)).Wal;
            final[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            PageChecksum.Write(new BufferSlice(final, 0, PAGE_SIZE));
            using var files = new Pair(null);
            files.Install(final, wal);
            files.Values("direct").Should().Equal(Final);
        }

        // The state after slots were reclaimed under a reader; the header names the chain of witnesses in the log.
        private static (byte[] Data, byte[] Wal) Reclaimed(string password, out List<(byte[] Data, byte[] Wal)> checkpoint)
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
                Task.Run(() =>
                {
                    for (var value = 2; value <= 5; value++) { Write(db, value); db.UserVersion = value; db.Checkpoint(); }
                }).GetAwaiter().GetResult();
            }
            var state = (data.ToArray(), log.ToArray());
            checkpoint = Record(data, log, () => db.Checkpoint());
            checkpoint.Add((data.ToArray(), log.ToArray()));
            return state;
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Reclaimed_log_is_cut_when_obsolete_and_kept_beside_an_older_copy(string password)
        {
            Reclaimed(password, out var images);
            var final = images.Last().Data;
            var log = images.Last(x => Obsolete(x, password, final)).Wal;
            var plain = ConvertedWalFiles.Plaintext(log, password);
            var frames = (plain.Length - HeaderJournal.Size) / WalChecksum.FrameSize;
            using var files = new Pair(password);
            for (var frame = -1; frame < frames; frame++)
            {
                files.Install(final, frame < 0 ? log : Damage(log, password, frame));
                files.Values("direct").Should().Equal(Final, "frame {0} was copied before", frame);
            }
            // The same creation time, but none of the values.
            var old = ConvertedWalFiles.Rewrite(images[0].Data, password, bytes =>
            {
                for (var page = 1; page < bytes.Length / PAGE_SIZE; page++)
                {
                    var slice = new BufferSlice(bytes, page * PAGE_SIZE, PAGE_SIZE);
                    if (slice[BasePage.P_PAGE_TYPE] != (byte)PageType.Data) continue;
                    slice[PAGE_SIZE / 2] ^= 1;
                    PageChecksum.Write(slice);
                }
                var header = new BufferSlice(bytes, 0, PAGE_SIZE);
                header[WalChecksum.SaltPosition] ^= 1;
                header.Clear(WalRetirement.RootPosition, WalRetirement.RootSize);
                PageChecksum.Write(header);
            });
            foreach (var wal in new[] { images[0].Wal, log, Damage(log, password, 0) })
            {
                files.Install(old, wal);
                files.RefusesTwice("direct");
            }
        }
    }
}
