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
    // What an open that refuses, fails or repeats leaves behind.
    public partial class ForeignWal_Tests
    {
        [Theory]
        [MemberData(nameof(Opens))]
        public void Refused_opens_leave_no_other_files(string password, string connection)
        {
            using var files = new Pair(password);
            files.Install(Crash(password, 2, checkpoint: true).Data, Crash(password, 1).Wal);
            for (var i = 0; i < 3; i++)
            {
                files.RefusesTwice(connection);
                // The coordination files of Shared; no copy of the log or of the data file.
                Directory.GetFiles(Path.GetDirectoryName(files.Filename)).Where(x => !x.EndsWith("-shm") && !x.EndsWith("-lock"))
                    .Should().BeEquivalentTo(files.Filename, files.LogName);
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("wal-secret")]
        public void Open_on_a_full_disk_costs_neither_file(string password)
        {
            // Every write of the open fails once, after a part of it; also those of an open that is repeated later.
            var obsolete = CheckpointImages(password, 4, out var final);
            var images = obsolete.Where(x => x.Wal.Length > Preamble(password)).ToList();
            images.Add((final, Damage(images.Last().Wal, password, 0)));
            using var files = new Pair(password);
            foreach (var image in images)
            for (var allowed = 0; ; allowed++)
            {
                using var data = new RecordingStream(image.Data);
                using var log = new RecordingStream(image.Wal);
                var left = allowed;
                data.Failing = log.Failing = () => left-- <= 0;
                var error = Xunit.Record.Exception(() => new LiteEngine(Settings(data, log, password, 4)).Dispose());
                data.Failing = log.Failing = null;
                files.Install(data.ToArray(), log.ToArray());
                files.Values("direct").Should().Equal(Final);
                if (left < 0) continue;
                error.Should().BeNull();
                if (image.Data.SequenceEqual(final)) allowed.Should().BeGreaterThan(0, "the open cuts the log");
                break;
            }
        }

        [Theory]
        [InlineData(null, "direct")]
        [InlineData("wal-secret", "direct")]
        [InlineData(null, "shared")]
        public void Auto_rebuild_of_a_file_marked_as_invalid_does_not_get_past_the_refusal(string password, string connection)
        {
            // The mark is what makes AutoRebuild act; the rebuild would replay or delete the log.
            using var files = new Pair(password);
            var data = ConvertedWalFiles.Rewrite(Crash(password, 2, checkpoint: true).Data, password, bytes =>
            {
                bytes[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
                PageChecksum.Write(new BufferSlice(bytes, 0, PAGE_SIZE));
            });
            ConnectionString Settings() => new ConnectionString
            {
                Filename = files.Filename, Password = password, AutoRebuild = true, SharedOneFile = false,
                Connection = connection == "shared" ? ConnectionType.Shared : ConnectionType.Direct
            };
            files.Install(data, Crash(password, 1).Wal);
            for (var i = 0; i < 2; i++)
            {
                Xunit.Record.Exception(() => { using var db = new LiteDatabase(Settings()); db.GetCollection("docs").Count(); })
                    .Should().BeAssignableTo<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_DATABASE);
                files.AssertUnchanged();
                Directory.GetFiles(Path.GetDirectoryName(files.Filename), "*backup*").Should().BeEmpty();
            }
            // Without the foreign log the same settings do rebuild.
            files.Install(data, new byte[0]);
            using (var db = new LiteDatabase(Settings())) db.GetCollection("docs").Count().Should().Be(Documents);
            Directory.GetFiles(Path.GetDirectoryName(files.Filename), "*backup*").Should().NotBeEmpty();
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Encrypted_file_and_log_stay_encrypted(string password)
        {
            // A cut log and the commits after it carry no plaintext of an encrypted database.
            var image = CheckpointImages(password, 4, out var final).Last(x => Obsolete(x, password, final));
            using var files = new Pair(password);
            files.Install(final, image.Wal);
            byte[] data, wal;
            using (var db = files.Database("direct"))
            {
                db.CheckpointSize = 0;
                Write(db, 6);
                (data, wal) = (Pair.Read(files.Filename), Pair.Read(files.LogName));
            }
            var marker = System.Text.Encoding.ASCII.GetBytes(new string('x', 32));
            bool Readable(byte[] bytes) => Enumerable.Range(0, bytes.Length - marker.Length).Any(i => bytes[i] == marker[0] && marker.SequenceEqual(bytes.Skip(i).Take(marker.Length)));
            wal.Length.Should().BeGreaterThan(PAGE_SIZE);
            Readable(wal).Should().Be(password == null);
            Readable(data).Should().Be(password == null);
        }

#if NET8_0_OR_GREATER
        [Theory]
        [InlineData("direct")]
        [InlineData("shared")]
        [InlineData("read-only")]
        public void Files_keep_their_rights(string connection)
        {
            if (OperatingSystem.IsWindows()) return;
            const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var files = new Pair(null);
            var image = CheckpointImages(null, 4, out var final).Last(x => Obsolete(x, null, final));
            foreach (var foreign in new[] { true, false })
            {
                files.Install(foreign ? Crash(null, 2, checkpoint: true).Data : final, foreign ? Crash(null, 1).Wal : image.Wal);
                File.SetUnixFileMode(files.Filename, mode);
                File.SetUnixFileMode(files.LogName, mode);
                if (foreign)
                {
                    files.RefusesTwice(connection);
                    // "The log was not changed" also holds for the rights of a log that more accounts may read.
                    File.SetUnixFileMode(files.LogName, mode | UnixFileMode.OtherRead);
                    files.RefusesTwice(connection);
                    File.GetUnixFileMode(files.LogName).Should().Be(mode | UnixFileMode.OtherRead);
                    File.SetUnixFileMode(files.LogName, mode);
                }
                else files.Values(connection).Should().Equal(Final);
                File.GetUnixFileMode(files.Filename).Should().Be(mode);
                if (File.Exists(files.LogName)) File.GetUnixFileMode(files.LogName).Should().Be(mode);
                else foreign.Should().BeFalse("a refused log stays");
            }
        }
#endif

        [Fact]
        public void Foreign_generations_in_one_log_are_compared_one_by_one()
        {
            // The first frame is a commit of a diverged copy; the frames after it were copied, and are newer versions of the same page.
            var images = CheckpointImages(null, 4, out var final);
            var stale = images.Last(x => Obsolete(x, null, final)).Wal;
            using var files = new Pair(null);
            files.Install(final, new byte[0]);
            byte[] diverged;
            using (var db = files.Database("direct"))
            {
                db.CheckpointSize = 0;
                db.GetCollection("docs").Update(new BsonDocument { ["_id"] = 1, ["value"] = 6, ["payload"] = new string('x', 700) });
                db.Checkpoint();
                db.GetCollection("docs").Update(new BsonDocument { ["_id"] = 1, ["value"] = 7, ["payload"] = new string('x', 700) });
                diverged = Pair.Read(files.LogName);
            }
            var page = new BufferSlice(diverged, 0, PAGE_SIZE);
            page.ReadBool(BasePage.P_IS_CONFIRMED).Should().BeTrue("the update is one frame");
            Enumerable.Range(1, (stale.Length - HeaderJournal.Size) / WalChecksum.FrameSize - 1)
                .Select(i => BitConverter.ToUInt32(stale, i * WalChecksum.FrameSize)).Should().Contain(page.ReadUInt32(BasePage.P_PAGE_ID));
            Buffer.BlockCopy(diverged, 0, stale, 0, WalChecksum.FrameSize);
            files.Install(final, stale);
            files.RefusesTwice("direct");
        }
    }
}
