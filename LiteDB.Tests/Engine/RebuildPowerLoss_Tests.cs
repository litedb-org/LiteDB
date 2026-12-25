#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Issues;
using LiteDB.Utils;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Power loss around the installation of a rebuild in Direct mode, which two-file Shared runs too. The model keeps every
    /// subset of the directory changes since the last directory sync (<see cref="RebuildDirectoryCrashDevice"/>).
    /// </summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class RebuildPowerLoss_Tests : IDisposable
    {
        private const int EIO = 5;
        private const int EINVAL = 22;
        private const int EROFS = 30;
        private const int ENFILE = 23;
        private const int EMFILE = 24;

        private readonly string _directory = Path.Combine(DatabaseDirectory(), "litedb-rebuild-power-" + Guid.NewGuid().ToString("N"));
        private readonly string _live;
        private readonly string _marker;

        public RebuildPowerLoss_Tests()
        {
            Directory.CreateDirectory(_directory);
            _live = Path.Combine(_directory, "data.db");
            _marker = RebuildRecovery.GetMarkerFilename(_live);
        }

        public void Dispose()
        {
            RebuildService.SimulateInstallFailure = null;
            RebuildService.SimulateMoveFailure = null;
            MappedRebuildRecovery.MappedRebuildStage = null;
            NativeFileSync.SimulateDirectoryErrno = null;
            NativeFileSync.SimulateErrno = null;
            WindowsFileRelease.DeleteDirectory(_directory);
        }

        private static string DatabaseDirectory() => NativeFileSyncCollection.DirectoryPath(Path.Combine(Path.GetTempPath(), "x.db"));

        private EngineSettings Settings(string password) => new EngineSettings { Filename = _live, Password = password, SharedOneFile = false };

        // Row 1 is in the data file, row 2 only in the log.
        private void Seed(string password)
        {
            byte[] data, log;
            using (var db = new LiteDatabase(new ConnectionString { Filename = _live, Password = password }))
            {
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                db.Checkpoint();
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
                data = TempFile.ReadAllBytesShared(_live);
                log = TempFile.ReadAllBytesShared(FileHelper.GetLogFile(_live));
            }
            File.WriteAllBytes(_live, data);
            File.WriteAllBytes(FileHelper.GetLogFile(_live), log);
        }

        private int[] Rows(string file, string password)
        {
            using var db = new LiteDatabase(new ConnectionString { Filename = file, Password = password });
            return db.GetCollection("rows").FindAll().Select(row => row["_id"].AsInt32).OrderBy(id => id).ToArray();
        }

        [Theory]
        [InlineData("old", "new", null, 6)]
        [InlineData("old", null, null, 6)]
        [InlineData(null, "new", null, 6)]
        [InlineData("old", "new", RebuildService.LiveStateOriginal, 9)]
        [InlineData("old", null, RebuildService.LiveStateOriginal, 9)]
        // The log cannot go back: the source is retracted and the replacement published again.
        [InlineData("old", "new", RebuildService.LiveStateReplacement, 10)]
        [InlineData("old", null, RebuildService.LiveStateReplacement, 10)]
        public void Every_state_after_a_power_loss_is_complete_or_guarded(string before, string after, string rollback, int barriers)
        {
            this.Seed(before);
            using var device = new RebuildDirectoryCrashDevice(_live);
            RebuildDirectoryCrashDevice.Image durable = null;
            RebuildService.SimulateInstallFailure = stage =>
            {
                device.Stage = stage;
                if (stage == "before-recovery-marker") device.Start();
                if (rollback != null && stage == "after-temp-install") throw new IOException("drive the rollback");
                if (rollback == RebuildService.LiveStateReplacement && stage == "before-log-rollback") throw new IOException("keep the log away");
            };

            var failure = Record.Exception(() => new RebuildService(Settings(before)).Rebuild(
                new RebuildOptions { Password = after, RemovePassword = after == null }));
            (failure?.Data[RebuildService.LiveStateDataKey] as string).Should().Be(rollback, failure?.ToString());
            RebuildService.SimulateInstallFailure = null;
            device.Armed = false;
            durable = device.Images.Last();
            // What had not been synced when the call returned may be lost as well.
            var count = device.Images.Count;
            device.Stage = "returned";
            device.IncludeReordering(durable, device.Read());
            device.Images.Count.Should().Be(count, "everything the finished rebuild did is durable");
            device.Barriers.Should().BeGreaterThanOrEqualTo(barriers, "each rename is durable before the next one");

            int guarded = 0, complete = 0;
            foreach (var image in device.Images.ToArray())
            {
                device.Restore(image);
                if (File.Exists(_marker))
                {
                    guarded++;
                    Action open = () => Rows(_live, before);
                    open.Should().Throw<LiteException>(image.Event).Which.ErrorCode.Should().Be(LiteException.REBUILD_INCOMPLETE);
                    // The documented way back: a backup that exists is the original.
                    this.PutBack("-backup", _live);
                    this.PutBack("-backup", FileHelper.GetLogFile(_live));
                    File.Delete(_marker);
                    Rows(_live, before).Should().Equal(new[] { 1, 2 }, image.Event);
                }
                else
                {
                    complete++;
                    var replaced = File.Exists(FileHelper.GetSuffixFile(_live, "-backup", false));
                    Rows(_live, replaced ? after : before).Should().Equal(new[] { 1, 2 }, image.Event);
                }
            }
            guarded.Should().BeGreaterThan(0);
            complete.Should().BeGreaterThan(1, "the states before and after the rebuild");

            device.Restore(durable);
            Rows(_live, rollback == RebuildService.LiveStateOriginal ? before : after).Should().Equal(1, 2);
        }

        private void PutBack(string suffix, string live)
        {
            var backup = FileHelper.GetSuffixFile(live, suffix, false);
            if (!File.Exists(backup)) return;
            File.Delete(live);
            File.Move(backup, live);
        }

        [Theory]
        [InlineData(1, "old", RebuildService.LiveStateOriginal)]   // the marker: nothing moved
        [InlineData(2, "old", RebuildService.LiveStateOriginal)]   // the log, the data file, the replacement: rolled back
        [InlineData(3, "old", RebuildService.LiveStateOriginal)]
        [InlineData(4, "old", RebuildService.LiveStateOriginal)]
        [InlineData(5, "old", RebuildService.LiveStateOriginal)]   // before the marker goes
        [InlineData(6, "new", RebuildService.LiveStateReplacement)] // the end: the replacement is durable already
        public void A_failed_directory_sync_fails_the_rebuild_and_leaves_a_complete_database(int failing, string password, string state)
        {
            this.Seed("old");
            var installing = false;
            var syncs = 0;
            RebuildService.SimulateInstallFailure = stage => installing |= stage == "before-recovery-marker";
            NativeFileSync.SimulateDirectoryErrno = _ => installing && ++syncs == failing ? EIO : 0;

            var failure = Record.Exception(() => new RebuildService(Settings("old")).Rebuild(new RebuildOptions { Password = "new" }));
            RebuildService.SimulateInstallFailure = null;
            NativeFileSync.SimulateDirectoryErrno = null;

            failure.Should().BeOfType<FileSyncException>().Which.Errno.Should().Be(EIO);
            if (failing > 1) failure.Data[RebuildService.LiveStateDataKey].Should().Be(state);
            File.Exists(_marker).Should().BeFalse();
            File.Exists(FileHelper.GetSuffixFile(_live, "-temp", false)).Should().BeFalse();
            Rows(_live, password).Should().Equal(1, 2);
        }

        [Theory]
        [InlineData(2)]
        [InlineData(4)]
        [InlineData(5)]
        public void Syncs_that_go_on_failing_keep_the_marker_and_the_original_pair(int first)
        {
            this.Seed("old");
            var installing = false;
            var syncs = 0;
            RebuildService.SimulateInstallFailure = stage => installing |= stage == "before-recovery-marker";
            NativeFileSync.SimulateDirectoryErrno = _ => installing && ++syncs >= first ? EIO : 0;
            var failure = Record.Exception(() => new RebuildService(Settings("old")).Rebuild(new RebuildOptions { Password = "new" }));
            RebuildService.SimulateInstallFailure = null;
            NativeFileSync.SimulateDirectoryErrno = null;

            failure.Should().BeOfType<FileSyncException>();
            failure.Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateOriginal);
            failure.Data[RebuildService.RollbackErrorsDataKey].Should().BeOfType<AggregateException>();
            File.Exists(FileHelper.GetSuffixFile(_live, "-temp", false)).Should().BeFalse();
            Action open = () => Rows(_live, "old");
            open.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.REBUILD_INCOMPLETE);
            File.Delete(_marker);
            Rows(_live, "old").Should().Equal(1, 2);
        }

        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void Storage_that_cannot_sync_a_directory_still_rebuilds(ConnectionType connection)
        {
            this.Seed("old");
            NativeFileSync.SimulateDirectoryErrno = _ => EINVAL;
            using (var db = new LiteDatabase(new ConnectionString { Filename = _live, Password = "old", Connection = connection, SharedOneFile = false }))
                db.Rebuild(new RebuildOptions { Password = "new" });
            NativeFileSync.SimulateDirectoryErrno = null;
            Rows(_live, "new").Should().Equal(1, 2);
        }

        [Theory]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        [InlineData(6)]
        public void After_one_sync_worked_no_later_one_may_be_unsupported(int failing)
        {
            this.Seed("old");
            var installing = false;
            var syncs = 0;
            RebuildService.SimulateInstallFailure = stage => installing |= stage == "before-recovery-marker";
            NativeFileSync.SimulateDirectoryErrno = _ => installing && ++syncs == failing ? EROFS : 0;
            Action rebuild = () => new RebuildService(Settings("old")).Rebuild(new RebuildOptions { Password = "new" });
            rebuild.Should().Throw<FileSyncException>().Which.Errno.Should().Be(EROFS);
            RebuildService.SimulateInstallFailure = null;
            NativeFileSync.SimulateDirectoryErrno = null;
            Rows(_live, failing == 6 ? "new" : "old").Should().Equal(1, 2);
        }

        [Theory]
        [InlineData(false, 1)] // the candidate, the source and the log go back, then the marker
        [InlineData(false, 2)]
        [InlineData(false, 3)]
        [InlineData(false, 4)]
        [InlineData(true, 3)]  // the source is retracted, the candidate published again, then the marker
        [InlineData(true, 4)]
        [InlineData(true, 5)]
        public void A_rollback_reports_a_sync_that_became_unsupported(bool republish, int failing)
        {
            this.Seed("old");
            var rollback = false;
            var syncs = 0;
            RebuildService.SimulateInstallFailure = stage =>
            {
                if (stage == "after-temp-install")
                {
                    rollback = true;
                    throw new IOException("drive the rollback");
                }
                if (republish && stage == "before-log-rollback") throw new IOException("keep the log away");
            };
            NativeFileSync.SimulateDirectoryErrno = _ => rollback && ++syncs == failing ? EROFS : 0;
            var failure = Record.Exception(() => new RebuildService(Settings("old")).Rebuild(new RebuildOptions { Password = "new" }));
            RebuildService.SimulateInstallFailure = null;
            NativeFileSync.SimulateDirectoryErrno = null;

            failure.Data[RebuildService.RollbackErrorsDataKey].Should().BeOfType<AggregateException>()
                .Which.InnerExceptions.OfType<FileSyncException>().Should().ContainSingle().Which.Errno.Should().Be(EROFS);
            failure.Data[RebuildService.LiveStateDataKey].Should().Be(republish ? RebuildService.LiveStateReplacement : RebuildService.LiveStateOriginal);
            File.Exists(_marker).Should().Be(failing == (republish ? 5 : 4), "only the last sync decides about the marker");
            File.Delete(_marker);
            Rows(_live, republish ? "new" : "old").Should().Equal(1, 2);
        }

        [Fact]
        public void A_callers_log_stream_follows_a_replacement_that_a_failed_rebuild_left()
        {
            using var log = new MemoryStream();
            using (var engine = new LiteEngine(new EngineSettings { Filename = _live, Password = "old", LogStream = log }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                var guarded = false;
                NativeFileSync.SimulateDirectoryErrno = _ =>
                {
                    guarded |= File.Exists(_marker);
                    return guarded && !File.Exists(_marker) ? EIO : 0;
                };
                Action rebuild = () => db.Rebuild(new RebuildOptions { Password = "new" });
                rebuild.Should().Throw<FileSyncException>().Which.Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateReplacement);
                NativeFileSync.SimulateDirectoryErrno = null;
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
            }
            Rows(_live, "new").Should().Equal(1, 2);
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData("old", false)]
        [InlineData(null, true)]
        [InlineData("old", true)]
        public void The_copy_of_a_callers_log_stays_when_the_original_is_not_live(string password, bool incomplete)
        {
            var copy = FileHelper.GetSuffixFile(FileHelper.GetLogFile(_live), "-backup", false);
            var settings = Settings(password);
            using var log = new MemoryStream();
            settings.LogStream = log;
            var db = new LiteDatabase(new LiteEngine(settings));
            db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            var bytes = log.ToArray();
            var guarded = false;
            string marker = null;
            RebuildService.SimulateInstallFailure = stage =>
            {
                if (stage == "after-source-backup") marker = File.ReadAllText(_marker);
                if (incomplete && (stage == "after-temp-install" || stage == "before-source-rollback" ||
                    stage == "before-candidate-republish")) throw new IOException(stage);
            };
            NativeFileSync.SimulateDirectoryErrno = _ =>
            {
                guarded |= File.Exists(_marker);
                return !incomplete && guarded && !File.Exists(_marker) ? EIO : 0;
            };
            var failure = Record.Exception(() => db.Rebuild());
            RebuildService.SimulateInstallFailure = null;
            NativeFileSync.SimulateDirectoryErrno = null;

            failure.Should().NotBeNull();
            failure.Data[RebuildService.LiveStateDataKey].Should().Be(incomplete ? RebuildService.LiveStateIncomplete : RebuildService.LiveStateReplacement);
            File.ReadAllBytes(copy).Should().Equal(bytes);
            marker.Should().Contain("Backup WAL: " + copy + "\n", "whoever recovers by hand needs the file that exists");
            if (incomplete) Record.Exception(() => db.Dispose());
            else using (db) db.GetCollection("rows").Count().Should().Be(1);
        }

        [Theory]
        [InlineData("before-recovery-marker-flush")] // the marker is incomplete and cannot be deleted
        [InlineData("before-recovery-marker-delete")]
        [InlineData("sync")]
        public void The_copy_of_a_callers_log_stays_with_a_marker_that_stays(string failing)
        {
            var copy = FileHelper.GetSuffixFile(FileHelper.GetLogFile(_live), "-backup", false);
            var settings = Settings(null);
            using var log = new MemoryStream();
            settings.LogStream = log;
            var db = new LiteDatabase(new LiteEngine(settings));
            db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            db.Checkpoint();
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
            var moved = false;
            RebuildService.SimulateInstallFailure = stage =>
            {
                moved |= stage == "after-source-backup";
                if (stage == failing) throw new IOException(stage);
            };
            RebuildService.SimulateMoveFailure = (_, target) => { if (failing == "before-recovery-marker-flush" && target == null) throw new IOException("stays"); };
            NativeFileSync.SimulateDirectoryErrno = _ => failing == "sync" && moved ? EIO : 0;
            var failure = Record.Exception(() => db.Rebuild());
            RebuildService.SimulateInstallFailure = null;
            RebuildService.SimulateMoveFailure = null;
            NativeFileSync.SimulateDirectoryErrno = null;

            failure.Should().NotBeNull();
            File.Exists(_marker).Should().BeTrue();
            Record.Exception(() => db.Dispose());
            File.Move(copy, FileHelper.GetLogFile(_live));
            File.Delete(_marker);
            Rows(_live, null).Should().Equal(1, 2);
        }

        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void One_file_recovery_with_a_callers_log_is_not_confused_by_its_copy(bool undone)
        {
            using var log = new MemoryStream();
            EngineSettings OneFile() => new EngineSettings { Filename = _live, LogStream = log, SharedOneFile = true };
            using (var db = new LiteDatabase(new SharedEngine(OneFile())))
            {
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                RebuildService.SimulateInstallFailure = stage =>
                {
                    if (stage == "before-recovery-marker-delete" || (undone && stage == "after-source-backup") ||
                        (!undone && (stage == "before-candidate-rollback" || stage == "before-source-rollback"))) throw new IOException(stage);
                };
                Record.Exception(() => db.Rebuild()).Data[RebuildService.LiveStateDataKey].Should()
                    .Be(undone ? RebuildService.LiveStateOriginal : RebuildService.LiveStateReplacement);
                RebuildService.SimulateInstallFailure = null;
                Record.Exception(() => db.Dispose());
            }
            LiteDatabase.ReleaseAllIdle();
            File.Exists(_marker).Should().BeTrue();
            File.Exists(FileHelper.GetSuffixFile(FileHelper.GetLogFile(_live), "-backup", false)).Should().BeTrue();

            using (var db = new LiteDatabase(new SharedEngine(OneFile()))) db.GetCollection("rows").Count().Should().Be(1);
            File.Exists(_marker).Should().BeFalse();
        }

        [Fact]
        public void The_copy_of_a_callers_log_stays_when_the_end_of_the_undo_is_not_synced()
        {
            var settings = Settings(null);
            using var log = new MemoryStream();
            settings.LogStream = log;
            using var db = new LiteDatabase(new LiteEngine(settings));
            db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            var guarded = false;
            RebuildService.SimulateInstallFailure = stage => { if (stage == "after-temp-install") throw new IOException(stage); };
            NativeFileSync.SimulateDirectoryErrno = _ =>
            {
                guarded |= File.Exists(_marker);
                return guarded && !File.Exists(_marker) ? EIO : 0;
            };
            var failure = Record.Exception(() => db.Rebuild());
            RebuildService.SimulateInstallFailure = null;
            NativeFileSync.SimulateDirectoryErrno = null;

            failure.Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateOriginal);
            File.Exists(_marker).Should().BeFalse();
            File.Exists(FileHelper.GetSuffixFile(FileHelper.GetLogFile(_live), "-backup", false)).Should()
                .BeTrue("a power loss can bring back the marker, which names it");
            db.GetCollection("rows").Count().Should().Be(1);
        }

        [Theory]
        [InlineData(null, null)]
        [InlineData("old", "old")]
        [InlineData("old", "new")]
        public void A_failed_close_refuses_the_rebuild_of_a_database_with_a_callers_log(string password, string after)
        {
            using var log = new MemoryStream();
            EngineSettings Over() { var settings = Settings(password); settings.LogStream = log; return settings; }
            var db = new LiteDatabase(new LiteEngine(Over()));
            for (var id = 1; id <= 50; id++) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = id });
            db.Checkpoint();
            for (var id = 51; id <= 100; id++) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = id });
            var failed = 0;
            NativeFileSync.SimulateErrno = path => Path.GetFileName(path) == Path.GetFileName(_live) && failed++ == 0 ? EIO : 0;
            var failure = Record.Exception(() => db.Rebuild(new RebuildOptions { Password = after }));
            NativeFileSync.SimulateErrno = null;

            failed.Should().BeGreaterThan(0);
            failure.Should().BeOfType<AggregateException>().Which.Message.Should().Contain("LogStream");
            Directory.GetFiles(_directory, "*-*").Should().BeEmpty();
            Record.Exception(() => db.Dispose());
            for (var i = 0; i < 2; i++)
                using (var again = new LiteDatabase(new LiteEngine(Over()))) again.GetCollection("rows").Count().Should().Be(100);
        }

        [Fact]
        public void A_failed_close_does_not_stop_the_rebuild_of_a_database_with_its_own_log()
        {
            using (var db = new LiteDatabase(new LiteEngine(Settings(null))))
            {
                for (var id = 1; id <= 50; id++) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = id });
                db.Checkpoint();
                for (var id = 51; id <= 100; id++) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = id });
                var failed = 0;
                NativeFileSync.SimulateErrno = path => Path.GetFileName(path) == Path.GetFileName(_live) && failed++ == 0 ? EIO : 0;
                db.Rebuild();
                NativeFileSync.SimulateErrno = null;
                failed.Should().BeGreaterThan(0);
                db.GetCollection("rows").Count().Should().Be(100);
            }
            Rows(_live, null).Should().HaveCount(100);
        }

        [Fact]
        public void A_second_failed_sync_does_not_hide_the_first()
        {
            this.Seed("old");
            var installing = false;
            var syncs = 0;
            RebuildService.SimulateInstallFailure = stage => installing |= stage == "before-recovery-marker";
            NativeFileSync.SimulateDirectoryErrno = _ => !installing ? 0 : ++syncs == 1 ? EIO : EROFS;
            Action rebuild = () => new RebuildService(Settings("old")).Rebuild(new RebuildOptions { Password = "new" });
            rebuild.Should().Throw<FileSyncException>().Which.Errno.Should().Be(EIO);
            RebuildService.SimulateInstallFailure = null;
            NativeFileSync.SimulateDirectoryErrno = null;
            syncs.Should().Be(2);
            File.Exists(_marker).Should().BeFalse();
            Rows(_live, "old").Should().Equal(1, 2);
        }

        [Fact]
        public void A_marker_that_cannot_be_looked_up_counts_as_there()
        {
            if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) return;
            var closed = Path.Combine(_directory, "closed");
            Directory.CreateDirectory(closed);
            RebuildRecovery.CanBeGuarded(Path.Combine(closed, "data.db")).Should().BeFalse();
            File.SetUnixFileMode(closed, UnixFileMode.None);
            try { RebuildRecovery.CanBeGuarded(Path.Combine(closed, "data.db")).Should().BeTrue(); }
            finally { File.SetUnixFileMode(closed, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        }

        [Fact]
        public void A_marker_that_cannot_be_discarded_does_not_hide_the_first_error()
        {
            var blocked = Path.Combine(_directory, "blocked");
            Directory.CreateDirectory(blocked);
            RebuildRecovery.Discard(blocked);
            RebuildRecovery.Retract(blocked);
            Directory.Exists(blocked).Should().BeTrue();
        }

        [Fact]
        public void A_log_stream_that_cannot_be_synced_refuses_the_password_change()
        {
            var name = Path.Combine(_directory, "caller.log");
            var settings = Settings("old");
            using var log = new FileStream(name, FileMode.CreateNew, FileAccess.ReadWrite);
            settings.LogStream = log;
            using var db = new LiteDatabase(new LiteEngine(settings));
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            db.Checkpoint();
            // Checkpoint keeps the first page of an encrypted log, so the change has something to empty.
            log.Length.Should().BeGreaterThan(0);
            NativeFileSync.SimulateErrno = path => Path.GetFileName(path) == "caller.log" && log.Length == 0 ? EIO : 0;
            Action rebuild = () => db.Rebuild(new RebuildOptions { Password = "new" });
            rebuild.Should().Throw<IOException>().WithMessage("*LogStream*").WithInnerException<FileSyncException>();
            NativeFileSync.SimulateErrno = null;
            Directory.GetFiles(_directory, "*-*").Should().BeEmpty();
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
            db.GetCollection("rows").Count().Should().Be(2);
        }

        [OneFileFact]
        public void One_file_recovery_keeps_the_marker_when_it_cannot_sync()
        {
            this.Seed("old");
            LiteDatabase Shared() => new LiteDatabase(new ConnectionString { Filename = _live, Password = "old", Connection = ConnectionType.Shared, SharedOneFile = true });
            using (var db = Shared())
            {
                // The installation is undone completely, and only the marker stays.
                RebuildService.SimulateInstallFailure = stage => { if (stage == "before-recovery-marker-delete") throw new IOException(stage); };
                Record.Exception(() => db.Rebuild()).Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateOriginal);
                RebuildService.SimulateInstallFailure = null;
            }
            LiteDatabase.ReleaseIdle(_live);
            File.Exists(_marker).Should().BeTrue();

            var recovering = false;
            MappedRebuildRecovery.MappedRebuildStage = stage => recovering |= stage == "recovery-verified";
            NativeFileSync.SimulateDirectoryErrno = _ => recovering ? EINVAL : 0;
            Action open = () => { using var db = Shared(); db.GetCollection("rows").Count(); };
            open.Should().Throw<FileSyncException>();
            MappedRebuildRecovery.MappedRebuildStage = null;
            NativeFileSync.SimulateDirectoryErrno = null;
            File.Exists(_marker).Should().BeTrue("nothing proves that the original pair is on the disk");
            LiteDatabase.ReleaseIdle(_live);
            using (var db = Shared()) db.GetCollection("rows").Count().Should().Be(2);
            File.Exists(_marker).Should().BeFalse();
        }

        [Fact]
        public void The_copy_of_a_callers_log_is_synced_before_anything_moves()
        {
            var copy = FileHelper.GetSuffixFile(FileHelper.GetLogFile(_live), "-backup", false);
            var settings = Settings(null);
            using var log = new MemoryStream();
            settings.LogStream = log;
            using var db = new LiteDatabase(new LiteEngine(settings));
            db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            var syncs = 0;
            NativeFileSync.SimulateErrno = path =>
            {
                if (Path.GetFileName(path) != Path.GetFileName(copy)) return 0;
                syncs++;
                return EIO;
            };
            Action rebuild = () => db.Rebuild();
            rebuild.Should().Throw<FileSyncException>();
            NativeFileSync.SimulateErrno = null;
            syncs.Should().Be(1);
            Directory.GetFiles(_directory, "*-*").Should().BeEmpty("neither a copy nor a replacement stays");
            db.GetCollection("rows").Count().Should().Be(1);
        }

        [Fact]
        public void A_lasting_shortage_of_file_descriptors_fails_the_rebuild()
        {
            this.Seed("old");
            var installing = false;
            var timeout = RebuildRecovery.DescriptorTimeout;
            RebuildRecovery.DescriptorTimeout = TimeSpan.FromMilliseconds(200);
            try
            {
                RebuildService.SimulateInstallFailure = stage => installing |= stage == "before-recovery-marker";
                NativeFileSync.SimulateDirectoryErrno = _ => installing ? ENFILE : 0;
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                Action rebuild = () => new RebuildService(Settings("old")).Rebuild(new RebuildOptions { Password = "new" });
                rebuild.Should().Throw<FileSyncException>().Which.Errno.Should().Be(ENFILE);
                elapsed.ElapsedMilliseconds.Should().BeGreaterThanOrEqualTo(190, "it waits for a descriptor first");
            }
            finally { RebuildRecovery.DescriptorTimeout = timeout; }
            timeout.Should().Be(TimeSpan.FromSeconds(5));
            RebuildService.SimulateInstallFailure = null;
            NativeFileSync.SimulateDirectoryErrno = null;
            File.Exists(_marker).Should().BeFalse("nothing had moved");
            Rows(_live, "old").Should().Equal(1, 2);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_short_shortage_of_file_descriptors_is_waited_out(bool rollback)
        {
            this.Seed("old");
            var refused = 0;
            var installing = false;
            RebuildService.SimulateInstallFailure = stage =>
            {
                installing |= stage == "before-recovery-marker";
                if (rollback && stage == "after-temp-install") throw new IOException("drive the rollback");
            };
            NativeFileSync.SimulateDirectoryErrno = _ => installing && refused++ % 3 < 2 ? EMFILE : 0;
            var failure = Record.Exception(() => new RebuildService(Settings("old")).Rebuild(new RebuildOptions { Password = "new" }));
            RebuildService.SimulateInstallFailure = null;
            NativeFileSync.SimulateDirectoryErrno = null;

            (failure != null).Should().Be(rollback, failure?.ToString());
            failure?.Data[RebuildService.RollbackErrorsDataKey].Should().BeNull();
            refused.Should().BeGreaterThan(6);
            File.Exists(_marker).Should().BeFalse();
            Rows(_live, rollback ? "old" : "new").Should().Equal(1, 2);
        }

        public static TheoryData<ConnectionType, int> FailedSyncs()
        {
            var data = new TheoryData<ConnectionType, int>();
            // A Direct connection has no log left to move when it rebuilds, a Shared one has.
            for (var failing = 1; failing <= 5; failing++) data.Add(ConnectionType.Direct, failing);
            for (var failing = 1; failing <= 6; failing++) data.Add(ConnectionType.Shared, failing);
            return data;
        }

        [Theory]
        [MemberData(nameof(FailedSyncs))]
        public void An_open_connection_goes_on_after_a_failed_directory_sync(ConnectionType connection, int failing)
        {
            this.Seed("old");
            var installing = false;
            var syncs = 0;
            using (var db = new LiteDatabase(new ConnectionString { Filename = _live, Password = "old", Connection = connection, SharedOneFile = false }))
            {
                RebuildService.SimulateInstallFailure = stage => installing |= stage == "before-recovery-marker";
                NativeFileSync.SimulateDirectoryErrno = _ => installing && ++syncs == failing ? EIO : 0;
                Action rebuild = () => db.Rebuild(new RebuildOptions { Password = "new" });
                rebuild.Should().Throw<FileSyncException>();
                RebuildService.SimulateInstallFailure = null;
                NativeFileSync.SimulateDirectoryErrno = null;

                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 3 });
                db.GetCollection("rows").Count().Should().Be(3);
            }
            Rows(_live, failing == (connection == ConnectionType.Direct ? 5 : 6) ? "new" : "old").Should().Equal(1, 2, 3);
        }

        [OneFileTheory]
        [InlineData(1, EIO)] // the pending record
        [InlineData(2, EIO)] // the published guard
        [InlineData(1, EINVAL)] // one-file Shared needs the sync
        [InlineData(2, EINVAL)]
        public void One_file_shared_goes_on_when_a_sync_fails_before_anything_moved(int failing, int errno)
        {
            this.Seed("old");
            var installing = false;
            var syncs = 0;
            using (var db = new LiteDatabase(new ConnectionString { Filename = _live, Password = "old", Connection = ConnectionType.Shared, SharedOneFile = true }))
            {
                MappedRebuildRecovery.MappedRebuildStage = stage => installing |= stage == "before-recovery-marker";
                var retracted = false;
                NativeFileSync.SimulateDirectoryErrno = _ =>
                {
                    if (installing && ++syncs == failing) return errno;
                    retracted |= syncs == failing + 1 && !File.Exists(_marker);
                    return 0;
                };
                Action rebuild = () => db.Rebuild(new RebuildOptions { Password = "new" });
                rebuild.Should().Throw<FileSyncException>();
                MappedRebuildRecovery.MappedRebuildStage = null;
                NativeFileSync.SimulateDirectoryErrno = null;

                File.Exists(_marker).Should().BeFalse();
                File.Exists(_marker + ".pending").Should().BeFalse();
                if (failing == 2) retracted.Should().BeTrue("a power loss must not bring the guard back");
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 3 });
                db.GetCollection("rows").Count().Should().Be(3);
            }
            LiteDatabase.ReleaseIdle(_live);
            Rows(_live, "old").Should().Equal(1, 2, 3);
        }

        [OneFileTheory]
        [InlineData(false)] // from the start: the checkpoint before the rebuild refuses
        [InlineData(true)]  // only during the installation
        public void One_file_shared_refuses_to_rebuild_without_a_directory_sync(bool late)
        {
            this.Seed("old");
            var installing = !late;
            using (var db = new LiteDatabase(new ConnectionString { Filename = _live, Password = "old", Connection = ConnectionType.Shared, SharedOneFile = true }))
            {
                db.GetCollection("rows").Count().Should().Be(2);
                RebuildService.SimulateInstallFailure = stage => installing |= stage == "after-log-backup";
                NativeFileSync.SimulateDirectoryErrno = _ => installing ? EINVAL : 0;
                Action rebuild = () => db.Rebuild(new RebuildOptions { Password = "new" });
                rebuild.Should().Throw<IOException>();
            }
            RebuildService.SimulateInstallFailure = null;
            NativeFileSync.SimulateDirectoryErrno = null;
            // A guard that stayed is recovered by the next one-file open.
            using (var db = new LiteDatabase(new ConnectionString { Filename = _live, Password = "old", Connection = ConnectionType.Shared, SharedOneFile = true }))
                db.GetCollection("rows").Count().Should().Be(2);
        }

        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void The_open_connection_syncs_the_renames_too(ConnectionType connection)
        {
            this.Seed("old");
            var stage = "";
            var synced = new List<string>();
            RebuildService.SimulateInstallFailure = value => stage = value;
            NativeFileSync.SimulateDirectoryErrno = directory =>
            {
                directory.Should().Be(_directory);
                synced.Add(stage + (File.Exists(_marker) ? ":guarded" : ""));
                return 0;
            };
            using (var db = new LiteDatabase(new ConnectionString { Filename = _live, Password = "old", Connection = connection, SharedOneFile = false }))
            {
                db.Rebuild(new RebuildOptions { Password = "new" });
                db.GetCollection("rows").Count().Should().Be(2);
            }
            // The marker, the replacement (a log is moved only if one is left), before and after the marker goes.
            synced.Should().ContainInOrder("before-recovery-marker-flush:guarded", "before-source-backup:guarded",
                "before-temp-install:guarded", "before-recovery-marker-delete:guarded", "before-recovery-marker-delete");
        }
    }
}
#endif
