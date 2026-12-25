using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Another program (virus scanner, sync client, backup) opens the files of a rebuild while it installs. On Windows
    /// such a handle refuses a rename unless it shares deletion. The rebuild and its undo wait for it.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class RebuildHeldFiles_Tests : IDisposable
    {
        private const int SharingViolation = unchecked((int)0x80070020);

        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-held-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "data.db");
        private string Backup => Path.Combine(_directory, "data-backup.db");
        private string Temp => Path.Combine(_directory, "data-temp.db");
        private string Marker => RebuildRecovery.GetMarkerFilename(Filename);

        public RebuildHeldFiles_Tests() => Directory.CreateDirectory(_directory);

        public void Dispose()
        {
            RebuildService.SimulateInstallFailure = null;
            RebuildService.SimulateMoveFailure = null;
            RebuildService.UndoTimeoutSeconds = 30;
            DatabaseFileIdentity.ChangedIdentity = null;
            WindowsFileRelease.DeleteDirectory(_directory);
        }

        /// <summary>Source and target of every rename: forward, and in each way the undo can go.</summary>
        [Theory]
        [InlineData("data-log.db", "data-log-backup.db", null, null)]
        [InlineData("data.db", "data-backup.db", null, null)]
        [InlineData("data-temp.db", "data.db", null, null)]
        [InlineData("data.db", "data-temp.db", null, "original-restored")]
        [InlineData("data-backup.db", "data.db", null, "original-restored")]
        [InlineData("data-log-backup.db", "data-log.db", null, "original-restored")]
        [InlineData("data.db", "data-backup.db", "before-log-rollback", "replacement-published")]
        [InlineData("data-temp.db", "data.db", "before-log-rollback", "replacement-published")]
        public void A_rename_refused_for_a_moment_does_not_break_the_rebuild_or_its_undo(string source, string target, string undoFailure, string outcome)
        {
            using (var db = new LiteDatabase(Filename))
            {
                Seed(db);
                var undoing = outcome == null;
                var refused = 0;
                RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase == "after-temp-install" && outcome != null) { undoing = true; throw new IOException("injected " + phase); }
                    if (phase == undoFailure) throw new IOException("injected " + phase);
                };
                RebuildService.SimulateMoveFailure = (from, to) =>
                {
                    if (!undoing || Path.GetFileName(from) != source || Path.GetFileName(to) != target || refused == 3) return;
                    refused++;
                    throw new IOException("in use", SharingViolation);
                };
                var error = Record.Exception(() => db.Rebuild());
                RebuildService.SimulateInstallFailure = null;
                RebuildService.SimulateMoveFailure = null;
                refused.Should().Be(3);
                (error?.Data[RebuildService.LiveStateDataKey] as string).Should().Be(outcome, "" + error);
                AssertUsable(db);
            }
            AssertCold();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_marker_held_for_a_moment_does_not_guard_a_complete_database(bool undo)
        {
            using (var db = new LiteDatabase(Filename))
            {
                Seed(db);
                var refused = 0;
                RebuildService.UndoTimeoutSeconds.Should().Be(30);
                RebuildService.UndoTimeoutSeconds = 0; // the undo has used its time up: the marker still gets some
                RebuildService.SimulateInstallFailure = phase => { if (undo && phase == "after-temp-install") throw new IOException("injected"); };
                RebuildService.SimulateMoveFailure = (from, _) =>
                {
                    if (from != RebuildRecovery.GetMarkerFilename(Path.Combine(Path.GetDirectoryName(from), "data.db")) || refused == 3) return;
                    refused++;
                    throw new IOException("in use", SharingViolation);
                };
                var error = Record.Exception(() => db.Rebuild());
                RebuildService.SimulateInstallFailure = null;
                RebuildService.SimulateMoveFailure = null;
                refused.Should().Be(3);
                (error?.Data[RebuildService.LiveStateDataKey] as string).Should().Be(undo ? RebuildService.LiveStateOriginal : null, "" + error);
                AssertUsable(db);
            }
            AssertCold();
        }

        /// <summary>
        /// A program holds both files that the installation renames. Up to five seconds the rebuild waits and succeeds.
        /// Longer, it gives up, and the undo waits until the files are free.
        /// </summary>
        [Theory]
        [InlineData(1000)]
        [InlineData(7500)]
        public void Windows_files_held_by_another_program(int milliseconds)
        {
            if (!WindowsFileRelease.IsWindows) return; // Unix renames an open file; the test above simulates the refusal.
            using (var db = new LiteDatabase(Filename))
            {
                Seed(db);
                var handles = new List<FileStream>();
                Timer release = null;
                RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase != "before-temp-install") return;
                    foreach (var file in new[] { Backup, Temp }) handles.Add(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                    release = new Timer(_ => handles.ForEach(x => x.Dispose()), null, milliseconds, Timeout.Infinite);
                };
                var error = Record.Exception(() => db.Rebuild());
                RebuildService.SimulateInstallFailure = null;
                handles.Should().HaveCount(2);
                using (release) { }
                if (milliseconds < 5000) error.Should().BeNull();
                else error.Should().BeAssignableTo<IOException>().Which.Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateOriginal);
                AssertUsable(db);
            }
            AssertCold();
        }

        /// <summary>
        /// On FAT a file ID is the place of the directory entry: the original can get another one when the undo renames it
        /// back. The next rebuild must still move this process's locks to the new file.
        /// </summary>
        [Fact]
        public void A_file_whose_identity_changed_in_the_undo_keeps_its_admission()
        {
            using var fat = AdmissionTestHooks.VolumeUnder(DatabaseFileIdentity.CanonicalPath(_directory), StorageClass.Native, "vfat");
            using (var db = new LiteDatabase(Filename))
            {
                Seed(db);
                var original = DatabaseFileIdentity.At(Filename);
                RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase != "after-temp-install") return;
                    DatabaseFileIdentity.ChangedIdentity = identity => identity == original ? "moved-" + identity : null;
                    throw new IOException("injected " + phase);
                };
                Record.Exception(() => db.Rebuild()).Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateOriginal);
                RebuildService.SimulateInstallFailure = null;
                DatabaseFileIdentity.At(Filename).Should().StartWith("moved-");

                using (var second = new LiteDatabase(Filename)) second.GetCollection("rows").Count().Should().Be(2);
                db.Rebuild();
                using (var probe = new DatabaseFileLock(Filename, true, false, admission: true))
                    probe.Conflicts(DatabaseFileLock.Admission).Should().BeTrue("another process must be refused");
                AssertUsable(db);
            }
            AssertCold();
        }

        private static void Seed(LiteDatabase db)
        {
            db.CheckpointSize = 0; // the log exists when the rebuild installs
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            db.Checkpoint();
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
        }

        private void AssertUsable(LiteDatabase db)
        {
            File.Exists(Marker).Should().BeFalse();
            File.Exists(Temp).Should().BeFalse();
            db.GetCollection("rows").Count().Should().Be(2);
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 3 });
        }

        private void AssertCold()
        {
            using var db = new LiteDatabase(Filename);
            db.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 2, 3);
        }
    }
}
