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
    // Power loss and failed syncs in a rebuild of a database whose log is a stream of the caller.
    public partial class RebuildPowerLoss_Tests
    {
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
        [InlineData(null, null, true)]
        [InlineData("old", "new", true)]
        [InlineData("old", "new", false)]
        public void A_marker_that_comes_back_in_one_file_mode_keeps_the_finished_rebuild(string before, string after, bool withLogStream)
        {
            using var log = withLogStream ? new MemoryStream() : null;
            EngineSettings OneFile(string password) => new EngineSettings { Filename = _live, Password = password, LogStream = log, SharedOneFile = true };
            byte[] marker = null;
            using (var db = new LiteDatabase(new SharedEngine(OneFile(before))))
            {
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                db.Checkpoint();
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
                RebuildService.SimulateMoveFailure = (source, target) =>
                {
                    if (source == _marker && target == null) marker = File.ReadAllBytes(_marker);
                };
                NativeFileSync.SimulateDirectoryErrno = _ => marker == null ? 0 : EIO;
                Record.Exception(() => db.Rebuild(new RebuildOptions { Password = after }))
                    .Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateReplacement);
                NativeFileSync.SimulateDirectoryErrno = null;
                RebuildService.SimulateMoveFailure = null;
                File.Exists(_marker).Should().BeFalse();
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 3 });
            }
            LiteDatabase.ReleaseAllIdle();
            using (var db = new LiteDatabase(new SharedEngine(OneFile(after))))
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 4 });
            LiteDatabase.ReleaseAllIdle();

            // The power loss undoes the deletion that was not synced. The last byte can be lost, its place is not.
            foreach (var last in new byte[] { marker[marker.Length - 1], 255 })
            {
                marker[marker.Length - 1] = last;
                File.WriteAllBytes(_marker, marker);
                using (var db = new LiteDatabase(new SharedEngine(OneFile(after))))
                    db.GetCollection("rows").FindAll().Select(row => row["_id"].AsInt32).Should().Equal(1, 2, 3, 4);
                LiteDatabase.ReleaseAllIdle();
                File.Exists(_marker).Should().BeFalse();
            }
        }

        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_marker_that_cannot_be_deleted_does_not_say_that_the_rebuild_has_finished(bool undone)
        {
            using var log = new MemoryStream();
            EngineSettings OneFile() => new EngineSettings { Filename = _live, LogStream = log, SharedOneFile = true };
            using (var db = new LiteDatabase(new SharedEngine(OneFile())))
            {
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                db.Checkpoint();
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
                RebuildService.SimulateMoveFailure = (source, target) =>
                {
                    if (source == _marker && target == null) throw new IOException("held");
                };
                RebuildService.SimulateInstallFailure = stage =>
                {
                    if (!undone && (stage == "before-candidate-rollback" || stage == "before-source-rollback")) throw new IOException(stage);
                };
                Record.Exception(() => db.Rebuild()).Data[RebuildService.LiveStateDataKey].Should()
                    .Be(undone ? RebuildService.LiveStateOriginal : RebuildService.LiveStateReplacement);
                RebuildService.SimulateInstallFailure = null;
                RebuildService.SimulateMoveFailure = null;
                Record.Exception(() => db.Dispose());
            }
            LiteDatabase.ReleaseAllIdle();
            File.Exists(_marker).Should().BeTrue();

            using (var db = new LiteDatabase(new SharedEngine(OneFile())))
                db.GetCollection("rows").FindAll().Select(row => row["_id"].AsInt32).Should().Equal(1, 2);
            File.Exists(_marker).Should().BeFalse();
        }

        [Theory]
        [InlineData(null)]
        [InlineData("new")]
        public void An_undo_that_settles_on_the_replacement_empties_the_callers_log(string after)
        {
            using var log = new MemoryStream();
            EngineSettings With(string password) { var settings = Settings(password); settings.LogStream = log; return settings; }
            using (var db = new LiteDatabase(new LiteEngine(With(null))))
            {
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                RebuildService.SimulateInstallFailure = stage =>
                {
                    if (stage == "after-temp-install" || stage == "before-source-rollback") throw new IOException(stage);
                };
                var failure = Record.Exception(() => db.Rebuild(new RebuildOptions { Password = after }));
                RebuildService.SimulateInstallFailure = null;
                failure.Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateReplacement);
                File.Exists(FileHelper.GetSuffixFile(FileHelper.GetLogFile(_live), "-backup", false)).Should().BeTrue();
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
            }
            using (var db = new LiteDatabase(new LiteEngine(With(after)))) db.GetCollection("rows").Count().Should().Be(2);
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
    }
}
#endif
