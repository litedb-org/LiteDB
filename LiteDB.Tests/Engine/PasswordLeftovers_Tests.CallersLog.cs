using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    // A rebuild of a database whose log is a stream of the caller.
    public partial class PasswordLeftovers_Tests
    {
        public static TheoryData<ConnectionType, bool, string, string> LogStreams()
        {
            var data = new TheoryData<ConnectionType, bool, string, string>();
            foreach (var connection in new[] { ConnectionType.Direct, ConnectionType.Shared })
                foreach (var file in new[] { false, true })
                {
                    data.Add(connection, file, null, "new");
                    data.Add(connection, file, "old", "new");
                    data.Add(connection, file, "old", null);
                    data.Add(connection, file, "old", "old");
                    data.Add(connection, file, null, null);
                }
            return data;
        }

        private static byte[] Bytes(Stream stream)
        {
            using var copy = new MemoryStream();
            stream.Position = 0;
            stream.CopyTo(copy);
            return copy.ToArray();
        }

        [Theory]
        [MemberData(nameof(LogStreams))]
        public void A_callers_log_stream_works_after_a_rebuild(ConnectionType connection, bool file, string before, string after)
        {
            using var log = file ? new FileStream(Path.Combine(_directory, "caller.log"), FileMode.CreateNew, FileAccess.ReadWrite) : (Stream)new MemoryStream();
            var settings = new EngineSettings { Filename = _live, Password = before, LogStream = log };
            using (var db = Over(settings, connection))
            {
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(Rows(1, 50));
                log.Length.Should().BeGreaterThan(8192);
                var options = new RebuildOptions { Password = after, RemovePassword = after == null };
                var commits = Bytes(log);
                db.Rebuild(options);
                File.ReadAllBytes(LogBackup).Should().Equal(commits, "the stream had the only copy of the commit");
                db.GetCollection("rows").Insert(Rows(51, 1));
                Ids(db).Should().Equal(Enumerable.Range(1, 51));
            }
            LiteDatabase.ReleaseAllIdle();
            settings = new EngineSettings { Filename = _live, Password = after, LogStream = log };
            using (var db = Over(settings, connection))
            {
                db.GetCollection("rows").Insert(Rows(52, 1));
                Ids(db).Should().Equal(Enumerable.Range(1, 52));
            }
        }

        [Theory]
        [InlineData(null, false, ConnectionType.Direct)]
        [InlineData("old", false, ConnectionType.Direct)]
        [InlineData(null, true, ConnectionType.Direct)]
        [InlineData("old", true, ConnectionType.Direct)]
        [InlineData("old", false, ConnectionType.Shared)]
        public void A_rebuild_keeps_a_backup_of_a_callers_log(string password, bool damaged, ConnectionType connection)
        {
            using var log = new MemoryStream();
            byte[] bytes;
            using (var db = Over(new EngineSettings { Filename = _live, Password = password, LogStream = log }, connection))
            {
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(Rows(1, 1));
                db.Checkpoint();
                for (var id = 2; id < 100; id++) db.GetCollection("rows").Insert(Rows(id, 1));
                if (damaged) log.GetBuffer()[log.Length / 2] ^= 0x55;
                bytes = log.ToArray();

                db.Rebuild();
                if (damaged) Ids(db).Length.Should().BeInRange(1, 98);
                else Ids(db).Should().Equal(Enumerable.Range(1, 99));
            }

            var backup = Beside("-backup");
            var logBackup = LogBackup;
            File.ReadAllBytes(logBackup).Should().Equal(bytes);
            if (damaged) return;
            var restored = Path.Combine(_directory, "restored.db");
            File.Copy(backup, restored);
            File.Copy(logBackup, FileHelper.GetLogFile(restored));
            using (var db = Open(restored, password)) Ids(db).Should().Equal(Enumerable.Range(1, 99));
        }

        [Theory]
        [InlineData(ConnectionType.Direct, true, false, null)]
        [InlineData(ConnectionType.Direct, true, true, null)]
        [InlineData(ConnectionType.Direct, true, true, "new")]
        [InlineData(ConnectionType.Direct, false, false, null)]
        [InlineData(ConnectionType.Shared, true, false, null)]
        [InlineData(ConnectionType.Shared, true, true, "new")]
        public void A_callers_log_stream_on_the_usual_log_file_refuses_a_rebuild(ConnectionType connection, bool same, bool empty, string after)
        {
            // The rebuild moved the file away, the stream followed it, and the next open missed the later commits.
            var name = FileHelper.GetLogFile(_live);
            FileStream Usual() => new FileStream(name, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            var stray = new byte[] { 1, 2, 3 };
            using (var log = same ? Usual() : (Stream)new MemoryStream())
            {
                using var scratch = new MemoryStream();
                scratch.Write(new byte[5], 0, 5);
                using var db = Over(new EngineSettings { Filename = _live, LogStream = log, TempStream = scratch }, connection);
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(Rows(1, 5));
                if (empty) db.Checkpoint();
                if (!same) File.WriteAllBytes(name, stray);

                Action rebuild = () => db.Rebuild(new RebuildOptions { Password = after });
                rebuild.Should().Throw<InvalidOperationException>().WithMessage("*" + name + "*LogStream*");
                scratch.Length.Should().Be(5, "nothing is emptied before the refusal");
                db.GetCollection("rows").Insert(Rows(6, 3));
                Ids(db).Should().Equal(Enumerable.Range(1, 8));
                if (same) log.Length.Should().BeGreaterThan(0, "the commits are only in the log");
                Directory.GetFiles(_directory, "*-backup*").Should().BeEmpty();
                Directory.GetFiles(_directory, "*-temp*").Should().BeEmpty();
            }
            LiteDatabase.ReleaseAllIdle();
            if (!same)
            {
                File.ReadAllBytes(name).Should().Equal(stray);
                return;
            }
            using (var log = Usual())
            using (var db = Over(new EngineSettings { Filename = _live, LogStream = log }, connection))
                Ids(db).Should().Equal(Enumerable.Range(1, 8));
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData("new", false)]
        [InlineData(null, true)]
        public void A_callers_log_stream_that_cannot_be_written_refuses_a_rebuild(string after, bool empty)
        {
            byte[] data, log;
            using (var stream = new MemoryStream())
            using (var db = Over(new EngineSettings { Filename = _live, LogStream = stream }, ConnectionType.Direct))
            {
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(Rows(1, 5));
                if (empty) db.Checkpoint();
                data = TempFile.ReadAllBytesShared(_live);
                log = stream.ToArray();
            }
            File.WriteAllBytes(_live, data);
            using (var stream = new MemoryStream(log, writable: false))
            using (var db = Over(new EngineSettings { Filename = _live, LogStream = stream }, ConnectionType.Direct))
            {
                Action rebuild = () => db.Rebuild(new RebuildOptions { Password = after });
                rebuild.Should().Throw<IOException>().WithMessage("*read-only*");
                Ids(db).Should().Equal(Enumerable.Range(1, 5));
            }
            File.ReadAllBytes(_live).Should().Equal(data);
            Directory.GetFiles(_directory, "*-backup*").Should().BeEmpty();
        }

        [Theory]
        [InlineData(null, "new")]
        [InlineData("old", "new")]
        [InlineData("old", null)]
        public void A_password_change_that_cannot_empty_the_callers_log_loses_no_commit(string before, string after)
        {
            using var log = new FixedStream();
            EngineSettings With(string password, Stream stream) => new EngineSettings { Filename = _live, Password = password, LogStream = stream };
            using (var db = Over(With(before, log), ConnectionType.Direct))
            {
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(Rows(1, 9));
                log.Refuse = true;
                Action rebuild = () => db.Rebuild(new RebuildOptions { Password = after, RemovePassword = after == null });
                rebuild.Should().Throw<IOException>().WithMessage("*has every commit*");
            }
            // As after a crash between the installation and the end of the rebuild: the log has the old commits and password.
            var commits = log.ToArray();
            File.ReadAllBytes(LogBackup).Should().Equal(commits);
            Action open = () => new LiteEngine(With(after, log)).Dispose();
            open.Should().Throw<LiteException>();
            log.ToArray().Should().Equal(commits);
            using (var db = Over(With(after, new MemoryStream()), ConnectionType.Direct)) Ids(db).Should().Equal(Enumerable.Range(1, 9));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AutoRebuild_needs_a_log_stream_that_can_be_emptied(bool commits)
        {
            byte[] data, log;
            using (var stream = new MemoryStream())
            using (var db = Over(new EngineSettings { Filename = _live, LogStream = stream }, ConnectionType.Direct))
            {
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(Rows(1, 5));
                db.Checkpoint();
                if (commits) db.GetCollection("rows").Insert(Rows(6, 5));
                data = TempFile.ReadAllBytesShared(_live);
                log = stream.ToArray();
            }
            data[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            PageChecksum.Write(new BufferSlice(data, 0, Constants.PAGE_SIZE));
            File.WriteAllBytes(_live, data);
            int[] Open(Stream stream)
            {
                using var db = Over(new EngineSettings { Filename = _live, LogStream = stream, AutoRebuild = true }, ConnectionType.Direct);
                return Ids(db);
            }

            using var fixedLog = new MemoryStream(log, writable: false);
            if (commits)
            {
                Action open = () => Open(fixedLog);
                open.Should().Throw<IOException>().WithMessage("*writable copy*");
                File.ReadAllBytes(_live).Should().Equal(data);
                Directory.GetFiles(_directory, "*-*").Should().BeEmpty();
            }
            else Open(fixedLog).Should().Equal(1, 2, 3, 4, 5);

            using var copy = new MemoryStream();
            copy.Write(log, 0, log.Length);
            Open(copy).Should().Equal(Enumerable.Range(1, commits ? 10 : 5));
            Open(copy).Should().Equal(Enumerable.Range(1, commits ? 10 : 5));
        }

        [Fact]
        public void A_v4_file_is_not_upgraded_while_a_file_is_at_the_log_name_of_a_caller()
        {
            File.WriteAllBytes(_live, File.ReadAllBytes("../../../Resources/v4.db"));
            var before = File.ReadAllBytes(_live);
            File.WriteAllBytes(FileHelper.GetLogFile(_live), new byte[0]);
            using var log = new MemoryStream();
            Action open = () => new LiteEngine(new EngineSettings { Filename = _live, LogStream = log, Upgrade = true }).Dispose();
            open.Should().Throw<InvalidOperationException>().WithMessage("*upgrade*");
            File.ReadAllBytes(_live).Should().Equal(before);
            File.Delete(FileHelper.GetLogFile(_live));
            open.Should().NotThrow();
        }

        [Fact]
        public void An_empty_log_of_the_caller_is_not_copied()
        {
            using var log = new MemoryStream();
            using var db = Over(new EngineSettings { Filename = _live, LogStream = log }, ConnectionType.Direct);
            db.GetCollection("rows").Insert(Rows(1, 5));
            db.Checkpoint();
            db.Rebuild();
            File.Exists(Beside("-backup")).Should().BeTrue();
            File.Exists(LogBackup).Should().BeFalse();
        }

        [Fact]
        public void A_callers_log_that_cannot_be_read_leaves_no_copy()
        {
            using var log = new UnreadableStream();
            using var db = Over(new EngineSettings { Filename = _live, LogStream = log }, ConnectionType.Direct);
            db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(Rows(1, 9));
            // Only the copy fails: the rebuild has read the log before it.
            log.Refuse = () => File.Exists(LogBackup);
            Action rebuild = () => db.Rebuild();
            rebuild.Should().Throw<IOException>().WithMessage("unreadable");
            log.Refuse = null;
            log.Refused.Should().BeTrue();
            File.Exists(LogBackup).Should().BeFalse();
            File.Exists(Beside("-temp")).Should().BeFalse();
            Ids(db).Should().Equal(Enumerable.Range(1, 9));
        }

        private sealed class UnreadableStream : MemoryStream
        {
            public Func<bool> Refuse;
            public bool Refused;

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (Refuse?.Invoke() != true) return base.Read(buffer, offset, count);
                Refused = true;
                throw new IOException("unreadable");
            }
        }

#if NET8_0_OR_GREATER
        [Fact]
        public void The_copy_of_a_callers_log_has_the_rights_of_the_database()
        {
            if (OperatingSystem.IsWindows()) return;
            using var log = new MemoryStream();
            using var db = Over(new EngineSettings { Filename = _live, LogStream = log }, ConnectionType.Direct);
            db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(Rows(1, 9));
            const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            File.SetUnixFileMode(_live, mode);
            db.Rebuild();
            File.GetUnixFileMode(LogBackup).Should().Be(mode);
        }
#endif

        [Theory]
        [InlineData("before-recovery-marker")]
        [InlineData("after-source-backup")]
        public void A_failed_rebuild_keeps_the_callers_log_and_no_copy_of_it(string failing)
        {
            using var log = new MemoryStream();
            using var db = Over(new EngineSettings { Filename = _live, LogStream = log }, ConnectionType.Direct);
            db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(Rows(1, 9));
            RebuildService.SimulateInstallFailure = stage => { if (stage == failing) throw new IOException("stop"); };
            try
            {
                Action rebuild = () => db.Rebuild();
                rebuild.Should().Throw<IOException>();
            }
            finally { RebuildService.SimulateInstallFailure = null; }
            Ids(db).Should().Equal(Enumerable.Range(1, 9));
            File.Exists(LogBackup).Should().BeFalse();
            File.Exists(Beside("-temp")).Should().BeFalse();
        }
    }
}
