using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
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
            RebuildService.UndoTimeoutSeconds = RebuildService.DefaultUndoTimeoutSeconds;
            DatabaseFileIdentity.ChangedIdentity = null;
            WindowsFileRelease.DeleteDirectory(_directory);
        }

        /// <summary>
        /// Source and target of every rename: forward, and in each way the undo can go. Without a target: the deletion
        /// of the marker. With an empty one: locking the replacement.
        /// </summary>
        [Theory]
        [InlineData("data-temp.db", "", null, null)]
        [InlineData("data-rebuild.db", null, null, null)]
        [InlineData("data-rebuild.db", null, null, "original-restored")]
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
        /// Longer, it gives up, and the undo waits until the files are free: here seven seconds more.
        /// </summary>
        [WindowsTheory] // Unix renames an open file; the test above simulates the refusal.
        [InlineData(1000)]
        [InlineData(12000)]
        public void Windows_files_held_by_another_program(int milliseconds)
        {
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
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_file_whose_identity_changed_in_the_undo_keeps_its_admission(bool toTheReplacements)
        {
            using var fat = AdmissionTestHooks.VolumeUnder(DatabaseFileIdentity.CanonicalPath(_directory), StorageClass.Native, "vfat");
            using (var db = new LiteDatabase(Filename))
            {
                Seed(db);
                var original = DatabaseFileIdentity.At(Filename);
                string replacement = null;
                RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase != "after-temp-install") return;
                    replacement = DatabaseFileIdentity.At(Filename);
                    var moved = toTheReplacements ? replacement : "moved-" + original;
                    // The system can use the replacement's ID again for the next one, which is then another file.
                    DatabaseFileIdentity.ChangedIdentity = identity => identity == original ? moved : identity == replacement ? "later-" + identity : null;
                    throw new IOException("injected " + phase);
                };
                Record.Exception(() => db.Rebuild()).Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateOriginal);
                RebuildService.SimulateInstallFailure = null;
                DatabaseFileIdentity.At(Filename).Should().Be(toTheReplacements ? replacement : "moved-" + original);

                using (var second = new LiteDatabase(Filename)) second.GetCollection("rows").Count().Should().Be(2);
                db.Rebuild();
                using (var probe = new DatabaseFileLock(Filename, true, false, admission: true))
                    probe.Conflicts(DatabaseFileLock.Admission).Should().BeTrue("another process must be refused");
                AssertUsable(db);
            }
            AssertCold();
        }

        /// <summary>The undo's limit is for all of its steps, and each of them is tried once also after it.</summary>
        [Fact]
        public void An_undo_whose_renames_are_all_refused_keeps_the_replacement_within_one_limit()
        {
            RebuildService.DefaultUndoTimeoutSeconds.Should().Be(30);
            RebuildService.UndoTimeoutSeconds = 1;
            using (var db = new LiteDatabase(Filename))
            {
                Seed(db);
                var undoing = false;
                var tries = new List<string>();
                RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase != "after-temp-install") return;
                    undoing = true;
                    throw new IOException("injected " + phase);
                };
                RebuildService.SimulateMoveFailure = (from, to) =>
                {
                    if (!undoing) return;
                    tries.Add(Path.GetFileName(from));
                    // The marker has a time of its own then: a complete database is live.
                    if (to == null && tries.Count(x => x == "data-rebuild.db") == 4) return;
                    throw new IOException("in use", SharingViolation);
                };
                var error = Record.Exception(() => db.Rebuild());
                RebuildService.SimulateInstallFailure = null;
                RebuildService.SimulateMoveFailure = null;
                error.Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateReplacement);
                tries.Count(x => x == "data.db").Should().BeGreaterThan(1);
                tries.Count(x => x == "data-backup.db").Should().Be(1);
                tries.Count(x => x == "data-rebuild.db").Should().Be(4);
                AssertUsable(db);
            }
            AssertCold();
        }

        /// <summary>A program that lets go of a file can leave it denied for a moment: that wait begins only then.</summary>
        [Fact]
        public void A_file_that_is_denied_after_it_was_held_is_waited_out()
        {
            var tries = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            FileHelper.Exec(10, () =>
            {
                if (clock.ElapsedMilliseconds < 1500) throw new IOException("in use", SharingViolation);
                if (tries++ == 0) throw new UnauthorizedAccessException("denied");
            }, deniedTimeout: 1);
            tries.Should().Be(2);
        }

        /// <summary>Windows denies access to a name whose deletion waits for a handle. Only the undo waits: it has no other way.</summary>
        [Fact]
        public void A_denied_rename_fails_the_installation_at_once_and_is_waited_out_in_the_undo()
        {
            using (var db = new LiteDatabase(Filename))
            {
                Seed(db);
                var tries = new List<string>();
                RebuildService.SimulateMoveFailure = (from, to) =>
                {
                    if (to == "") return;
                    var step = Path.GetFileName(from) + ">" + Path.GetFileName(to);
                    tries.Add(step);
                    if (step == "data-temp.db>data.db" || tries.Count(x => x == step) <= 2 && tries.Contains("data-temp.db>data.db"))
                        throw new UnauthorizedAccessException("denied " + step);
                };
                var error = Record.Exception(() => db.Rebuild());
                RebuildService.SimulateMoveFailure = null;
                error.Should().BeOfType<UnauthorizedAccessException>().Which.Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateOriginal);
                tries.Distinct().Should().Equal("data-log.db>data-log-backup.db", "data.db>data-backup.db", "data-temp.db>data.db",
                    "data-backup.db>data.db", "data-log-backup.db>data-log.db", "data-rebuild.db>");
                tries.Count(x => x == "data-temp.db>data.db").Should().Be(1);
                foreach (var step in new[] { "data-backup.db>data.db", "data-log-backup.db>data-log.db", "data-rebuild.db>" })
                    tries.Count(x => x == step).Should().BeGreaterOrEqualTo(3);
                AssertUsable(db);
            }
            AssertCold();
        }

#if NET8_0_OR_GREATER
        /// <summary>The record of a one-file rebuild is written beside its place. A former one can still lie there.</summary>
        [OneFileFact]
        public void A_one_file_rebuild_waits_for_held_marker_files()
        {
            using (var db = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Shared, SharedOneFile = true }))
            {
                Seed(db);
                File.WriteAllText(Marker + ".pending", "left behind");
                var tries = new List<string>();
                RebuildService.SimulateMoveFailure = (from, to) =>
                {
                    if (!from.EndsWith(".pending")) return;
                    var step = to == null ? "delete" : "rename";
                    tries.Add(step);
                    if (tries.Count(x => x == step) > 2) return;
                    if (to == null) throw new IOException("in use", SharingViolation);
                    throw new UnauthorizedAccessException("denied");
                };
                db.Rebuild();
                RebuildService.SimulateMoveFailure = null;
                tries.Distinct().Should().Equal("delete", "rename");
                tries.Count.Should().BeGreaterOrEqualTo(6);
                AssertUsable(db);
            }
            AssertCold();
        }

        /// <summary>No file has moved yet when the folder with the new record cannot be synced: the record goes away again.</summary>
        [OneFileTheory]
        [InlineData(1)]
        [InlineData(2)]
        public void A_one_file_marker_that_could_not_be_saved_does_not_block(int failedSync)
        {
            using (var db = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Shared, SharedOneFile = true }))
            {
                Seed(db);
                var syncs = -1;
                MappedRebuildRecovery.MappedRebuildStage = stage => { if (stage == "before-recovery-marker") syncs = 0; };
                NativeFileSync.SimulateDirectoryErrno = _ => syncs >= 0 && ++syncs == failedSync ? 5 : 0;
                Exception error;
                try { error = Record.Exception(() => db.Rebuild()); }
                finally
                {
                    MappedRebuildRecovery.MappedRebuildStage = null;
                    NativeFileSync.SimulateDirectoryErrno = null;
                }
                syncs.Should().BeGreaterOrEqualTo(failedSync);
                error.Should().NotBeNull();
                File.Exists(Marker + ".pending").Should().BeFalse();
                AssertUsable(db);
            }
            AssertCold();
        }

        /// <summary>One-file Shared repairs an incomplete rebuild at the next open; its renames and deletions wait as well.</summary>
        [OneFileFact]
        public void The_recovery_of_an_incomplete_one_file_rebuild_waits_for_held_files()
        {
            var shared = new ConnectionString { Filename = Filename, Connection = ConnectionType.Shared, SharedOneFile = true };
            using (var db = new LiteDatabase(shared))
            {
                Seed(db);
                RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase == "after-temp-install" || phase == "before-source-rollback" || phase == "before-candidate-republish") throw new IOException("injected " + phase);
                };
                Record.Exception(() => db.Rebuild()).Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateIncomplete);
                RebuildService.SimulateInstallFailure = null;
            }
            var tries = new List<string>();
            RebuildService.SimulateMoveFailure = (from, to) =>
            {
                var step = Path.GetFileName(from) + ">" + Path.GetFileName(to);
                tries.Add(step);
                var count = tries.Count(x => x == step);
                if (count == 1) throw new IOException("in use", SharingViolation);
                if (count == 2) throw new UnauthorizedAccessException("denied " + step);
            };
            using (var db = new LiteDatabase(shared))
            {
                AssertUsable(db);
                RebuildService.SimulateMoveFailure = null;
            }
            tries.Distinct().Should().Equal("data-backup.db>data.db", "data-log-backup.db>data-log.db", "data-temp.db>", "data-rebuild.db>");
            tries.Count.Should().BeGreaterOrEqualTo(12);
            AssertCold();
        }
#endif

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
