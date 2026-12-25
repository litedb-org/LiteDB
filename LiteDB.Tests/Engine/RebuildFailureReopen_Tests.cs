using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Direct;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// #1958: a rebuild closes the engine first. When it fails and a complete database is at the live path, the
    /// same <see cref="LiteDatabase"/> works again; otherwise every later call says why it does not.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class RebuildFailureReopen_Tests : IDisposable
    {
        private const string Direct = "direct", Shared = "shared", SharedOneFile = "shared-one-file";

        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-1958-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "data.db");
        private string LogFile => FileHelper.GetLogFile(Filename);
        private string Marker => RebuildRecovery.GetMarkerFilename(Filename);
        private string Temp => FileHelper.GetSuffixFile(Filename, "-temp", false);

        public RebuildFailureReopen_Tests() => Directory.CreateDirectory(_directory);

        public static IEnumerable<object[]> Modes()
        {
            foreach (var mode in new[] { Direct, Shared, SharedOneFile })
            {
                if (mode == SharedOneFile && !RebuildReopenState_Tests.OneFileAvailable) continue;
                foreach (var password in new[] { null, "secret" })
                    foreach (var wal in new[] { false, true }) yield return new object[] { mode, password, wal };
            }
        }

        [Theory]
        [MemberData(nameof(Modes))]
        public void A_failed_build_leaves_the_same_database_usable(string mode, string password, bool wal)
        {
            using (var db = Open(password, mode))
            {
                Seed(db, wal);
                var files = DatabaseFiles();

                // No injected fault: the replacement cannot create its log where a directory is.
                var obstacle = Directory.CreateDirectory(FileHelper.GetLogFile(Temp));
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    Action rebuild = () => db.Rebuild(new RebuildOptions { Password = "never-applied" });
                    var error = rebuild.Should().Throw<Exception>().Which;
                    (error is IOException || error is UnauthorizedAccessException).Should().BeTrue("the cause is reported, not " + error);
                    error.Data.Contains(RebuildService.ReopenErrorDataKey).Should().BeFalse();
                    DatabaseFiles().Should().BeSubsetOf(files.Concat(new[] { Path.GetFileName(LogFile) }), "a failed build leaves nothing behind");

                    AssertRows(db, 2 + attempt);
                    db.GetCollection("rows").Insert(Row(3 + attempt));
                    AssertRows(db, 3 + attempt);
                }

                obstacle.Delete();
                db.Rebuild();
                AssertRows(db, 5);
                db.GetCollection("rows").Insert(Row(6));
            }
            AssertCold(password, 6);
        }

        [Theory]
        [InlineData(Direct)]
        [InlineData(Shared)]
        public void The_restored_original_keeps_its_password_and_collation(string mode)
        {
            using (var db = Open("old", mode))
            {
                Seed(db, wal: true);
                var collation = db.Collation.ToString();
                Fail("after-temp-install");
                Action rebuild = () => db.Rebuild(new RebuildOptions { Password = "new", Collation = new Collation("en-US/IgnoreCase") });
                rebuild.Should().Throw<IOException>().WithMessage("injected after-temp-install")
                    .Which.Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateOriginal);
                RebuildService.SimulateInstallFailure = null;

                db.Collation.ToString().Should().Be(collation).And.NotBe("en-US/IgnoreCase");
                AssertRows(db, 2);
                db.GetCollection("rows").Insert(Row(3));
            }
            AssertCold("old", 3);
        }

        [Theory]
        [InlineData(Direct)]
        [InlineData(Shared)]
        public void The_published_replacement_is_used_with_the_requested_password_and_collation(string mode)
        {
            using (var db = Open("old", mode))
            {
                Seed(db, wal: true);
                Fail("after-temp-install", "before-source-rollback");
                Action rebuild = () => db.Rebuild(new RebuildOptions { Password = "new", Collation = new Collation("en-US/IgnoreCase") });
                rebuild.Should().Throw<IOException>().WithMessage("injected after-temp-install")
                    .Which.Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateReplacement);
                RebuildService.SimulateInstallFailure = null;

                db.Collation.ToString().Should().Be("en-US/IgnoreCase");
                AssertRows(db, 2);
                db.GetCollection("rows").Insert(Row(3));

                // The host runs on the admission of the new file: a second facade joins the same core.
                using (var peer = Open("new", mode))
                {
                    AssertRows(peer, 3);
                    peer.GetCollection("rows").Insert(Row(4));
                }
                AssertRows(db, 4);
                db.Rebuild();
                AssertRows(db, 4);
            }
            AssertCold("new", 4);
            Action old = () => Open("old", Direct).Dispose();
            old.Should().Throw<LiteException>();
        }

        [Theory]
        [InlineData("before-source-retraction")]
        [InlineData("before-candidate-republish")]
        [InlineData("before-recovery-marker-delete")]
        public void An_incomplete_installation_is_never_opened_and_every_call_names_both_errors(string recoveryFailure)
        {
            using (var db = Open(null, Direct))
            {
                Seed(db, wal: true);
                Fail("after-temp-install", recoveryFailure, recoveryFailure == "before-recovery-marker-delete" ? null : "before-log-rollback");
                Action rebuild = () => db.Rebuild();
                var error = rebuild.Should().Throw<IOException>().WithMessage("injected after-temp-install").Which;
                RebuildService.SimulateInstallFailure = null;
                ReopenError(error).Should().BeOfType<LiteException>()
                    .Which.ErrorCode.Should().Be(LiteException.REBUILD_INCOMPLETE);
                File.Exists(Marker).Should().BeTrue();

                var files = Snapshot();
                AssertRefused(db, LiteException.REBUILD_INCOMPLETE, "injected after-temp-install", "recovery is incomplete");
                Snapshot().Should().Equal(files, "a refused call changes no file");
            }

            Action open = () => Open(null, Direct).Dispose();
            open.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.REBUILD_INCOMPLETE);

            // What the message of the marker says: a backup that exists is the original.
            foreach (var live in new[] { Filename, LogFile })
            {
                var backup = FileHelper.GetSuffixFile(live, "-backup", false);
                if (!File.Exists(backup)) continue;
                File.Delete(live);
                File.Move(backup, live);
            }
            File.Delete(Marker);
            AssertCold(null, 2);
        }

        [Fact]
        public void A_failed_reopen_reports_the_rebuild_error_and_its_own()
        {
            byte[] header = null;
            using (var db = Open(null, Direct))
            {
                Seed(db, wal: false);
                RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase != "before-recovery-marker") return;
                    header = SwapHeader(new byte[64]);
                    throw new IOException("injected " + phase);
                };
                Action rebuild = () => db.Rebuild();
                var error = rebuild.Should().Throw<IOException>().WithMessage("injected before-recovery-marker").Which;
                RebuildService.SimulateInstallFailure = null;
                var reopen = ReopenError(error).Should().BeAssignableTo<LiteException>().Which;
                var files = Snapshot();
                AssertRefused(db, reopen.ErrorCode, "injected before-recovery-marker", reopen.Message);
                Action use = () => db.GetCollection("rows").Count();
                use.Should().Throw<LiteException>().Which.InnerException.Should().BeOfType<AggregateException>()
                    .Which.InnerExceptions.Should().Equal(error, reopen);
                // A second connection of this process meets the closed core: it learns the reason too.
                Action second = () => Open(null, Direct).Dispose();
                second.Should().Throw<LiteException>().Where(x => x.ErrorCode == reopen.ErrorCode &&
                    x.Message.Contains("injected before-recovery-marker") && x.Message.Contains(reopen.Message));
                Snapshot().Should().Equal(files);
            }
            SwapHeader(header).Should().Equal(new byte[64], "the damaged file is evidence and was not written");
            AssertCold(null, 2);
        }

        [Fact]
        public void A_rebuilt_database_that_cannot_be_opened_says_so()
        {
            byte[] header = null;
            using (var db = Open(null, Direct))
            {
                Seed(db, wal: false);
                RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase == "after-temp-install") header = SwapHeader(new byte[64]);
                };
                Action rebuild = () => db.Rebuild();
                var error = rebuild.Should().Throw<LiteException>().Which;
                RebuildService.SimulateInstallFailure = null;
                AssertRefused(db, error.ErrorCode, "was rebuilt", error.Message);
            }
            SwapHeader(header).Should().Equal(new byte[64]);
            AssertCold(null, 2);
        }

        [Fact]
        public void A_core_without_admission_for_the_live_file_is_not_opened()
        {
            using (var db = Open(null, Direct))
            {
                Seed(db, wal: true);
                var canonical = DatabaseFileIdentity.CanonicalPath(Filename);
                Fail("after-temp-install", "before-source-rollback");
                NativeAdmission.ReplacementStage = (filename, stage) =>
                {
                    if (filename == canonical && stage == "before-rekey") throw new IOException("injected rekey");
                };
                try
                {
                    Action rebuild = () => db.Rebuild();
                    var error = rebuild.Should().Throw<IOException>().WithMessage("injected after-temp-install").Which;
                    ReopenError(error).Should().BeAssignableTo<IOException>()
                        .Which.Message.Should().Contain("Native replacement failed");
                }
                finally
                {
                    NativeAdmission.ReplacementStage = null;
                    RebuildService.SimulateInstallFailure = null;
                }
                AssertRefused(db, LiteException.ENGINE_DISPOSED, "injected after-temp-install", "Native replacement failed");
            }
            AssertCold(null, 2);
        }

        [Fact]
        public void A_dispose_during_the_failing_rebuild_stays_final()
        {
            var db = Open(null, Direct);
            Seed(db, wal: true);
            using var building = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            RebuildService.SimulateInstallFailure = phase =>
            {
                if (phase != "after-temp-install") return;
                building.Set();
                go.Wait(TimeSpan.FromSeconds(30));
                throw new IOException("injected " + phase);
            };
            var rebuild = Task.Factory.StartNew(() => Record.Exception(() => db.Rebuild()), TaskCreationOptions.LongRunning);
            building.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            using var disposing = new ManualResetEventSlim();
            var dispose = new Thread(() => { disposing.Set(); db.Dispose(); }) { IsBackground = true };
            dispose.Start();
            disposing.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            SpinWait.SpinUntil(() => (dispose.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(30)).Should().BeTrue();
            dispose.Join(100).Should().BeFalse("the rebuild still owns the files");
            go.Set();

            var error = rebuild.GetAwaiter().GetResult().Should().BeOfType<IOException>().Which;
            error.Message.Should().Be("injected after-temp-install");
            error.Data.Contains(RebuildService.ReopenErrorDataKey).Should().BeFalse("the core was open again before the Dispose closed it");
            dispose.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
            RebuildService.SimulateInstallFailure = null;

            Action use = () => db.GetCollection("rows").Count();
            use.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            // Nothing of the reopened core is left: no handle, no lock.
            WindowsFileRelease.Retry(() => new FileStream(Filename, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
            AssertCold(null, 2);
        }

        [Fact]
        public void A_rebuild_refused_before_the_close_keeps_the_open_transaction()
        {
            using (var db = Open(null, Direct))
            {
                Seed(db, wal: true);
                db.BeginTrans().Should().BeTrue();
                db.GetCollection("rows").Insert(Row(3));
                Action rebuild = () => db.Rebuild();
                rebuild.Should().Throw<LiteException>();
                db.GetCollection("rows").Insert(Row(4));
                db.Commit().Should().BeTrue();
                Action conflicting = () => db.Rebuild(new RebuildOptions { Password = "x", RemovePassword = true });
                conflicting.Should().Throw<ArgumentException>();
                AssertRows(db, 4);
            }
            AssertCold(null, 4);
        }

        [Fact]
        public void A_core_that_a_storage_failure_stopped_is_not_opened_by_a_rebuild()
        {
            DirectProcessHost host = null;
            try
            {
                using var db = Open(null, Direct);
                Seed(db, wal: true);
                host = DirectProcessHost.Attach(new EngineSettings { Filename = Filename });
                host.Engine.StopHost(new IOException("device failure"));
                host.Release((DirectFacadeLifetime)null);
                host = null;
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    Action rebuild = () => db.Rebuild();
                    rebuild.Should().Throw<Exception>().Which.Message.Should().Contain("device failure");
                    Action use = () => db.GetCollection("rows").Count();
                    use.Should().Throw<IOException>().WithMessage("*device failure*");
                }
            }
            finally { host?.Release((DirectFacadeLifetime)null); }
            AssertCold(null, 2);
        }

        [Fact]
        public void Commits_survive_when_the_checkpoint_before_the_rebuild_failed_too()
        {
            using (var engine = new LiteEngine(new EngineSettings { Filename = Filename }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                Seed(db, wal: true);
                engine.Pragma(Pragmas.CHECKPOINT, 1000);
                // As on a full disk: neither the close checkpoint nor the replacement can be written.
                var reached = 0;
                engine.SimulateDataWriteFail = _ => { reached++; throw new IOException("disk full"); };
                var obstacle = Directory.CreateDirectory(FileHelper.GetLogFile(Temp));
                Action rebuild = () => db.Rebuild();
                rebuild.Should().Throw<Exception>();
                reached.Should().BeGreaterThan(0, "the close checkpoint must have failed");
                obstacle.Delete();

                AssertRows(db, 2);
                db.GetCollection("rows").Insert(Row(3));
                db.Checkpoint();
                db.Rebuild();
                AssertRows(db, 3);
            }
            AssertCold(null, 3);
        }

        [Theory]
        [InlineData(Shared)]
        [InlineData(SharedOneFile)]
        public void Another_shared_connection_goes_on_after_the_failure(string mode)
        {
            if (mode == SharedOneFile && !RebuildReopenState_Tests.OneFileAvailable) return;
            using (var db = Open(null, mode))
            using (var peer = Open(null, mode))
            {
                Seed(db, wal: true);
                AssertRows(peer, 2);
                var obstacle = Directory.CreateDirectory(FileHelper.GetLogFile(Temp));
                Action rebuild = () => db.Rebuild();
                rebuild.Should().Throw<Exception>();
                obstacle.Delete();
                peer.GetCollection("rows").Insert(Row(3));
                AssertRows(db, 3);
                db.GetCollection("rows").Insert(Row(4));
                AssertRows(peer, 4);
            }
            AssertCold(null, 4);
        }

        [Fact]
        public void Calls_of_other_threads_recover_with_the_database()
        {
            using (var db = Open(null, Direct))
            {
                Seed(db, wal: true);
                var obstacle = Directory.CreateDirectory(FileHelper.GetLogFile(Temp));
                var stop = false;
                var inserted = 0;
                var calls = Task.Factory.StartNew(() =>
                {
                    var unexpected = new List<Exception>();
                    for (var id = 100; !Volatile.Read(ref stop); id++)
                    {
                        try { db.GetCollection("other").Insert(Row(id)); inserted++; }
                        catch (LiteException ex) when (ex.ErrorCode == LiteException.ENGINE_DISPOSED) { }
                        catch (Exception ex) { unexpected.Add(ex); }
                    }
                    return unexpected;
                }, TaskCreationOptions.LongRunning);
                for (var i = 0; i < 20; i++)
                {
                    Action rebuild = () => db.Rebuild();
                    rebuild.Should().Throw<Exception>().Which.Data.Contains(RebuildService.ReopenErrorDataKey).Should().BeFalse();
                }
                Volatile.Write(ref stop, true);
                calls.Wait(TimeSpan.FromSeconds(60)).Should().BeTrue();
                calls.Result.Should().BeEmpty();
                obstacle.Delete();
                inserted.Should().BeGreaterThan(0);
                AssertRows(db, 2);
                db.GetCollection("other").Count().Should().Be(inserted, "each confirmed insert is there once, each refused one is not");
            }
            AssertCold(null, 2);
        }

        public enum Damage { Moved, Deleted, Replaced, Truncated }

        public static IEnumerable<object[]> Damages() =>
            from damage in (Damage[])Enum.GetValues(typeof(Damage))
            from during in new[] { false, true }
            select new object[] { damage, during };

        /// <summary>
        /// The rebuild must neither create an empty database at the path nor go on in the file of somebody else:
        /// this process holds no lock on either, so a second process could write there as well.
        /// </summary>
        [Theory]
        [MemberData(nameof(Damages))]
        public void A_file_that_is_no_longer_the_admitted_one_is_not_opened(Damage damage, bool during)
        {
            // Windows keeps a file that Direct has open.
            if (WindowsFileRelease.IsWindows) return;
            var foreign = Path.Combine(_directory, "foreign.db");
            using (var other = new LiteDatabase(foreign)) other.GetCollection("foreign").Insert(Row(1));
            var foreignBytes = File.ReadAllBytes(foreign);
            var moved = Path.Combine(_directory, "moved.db");

            void Strike()
            {
                if (damage == Damage.Truncated)
                {
                    File.Copy(Filename, moved);
                    using var file = new FileStream(Filename, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    file.SetLength(0);
                    return;
                }
                File.Move(Filename, moved);
                if (damage == Damage.Deleted) File.Delete(moved);
                if (damage == Damage.Replaced) File.Move(foreign, Filename);
            }

            using (var db = Open(null, Direct))
            {
                Seed(db, wal: false);
                if (!during) Strike();
                else RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase != "before-recovery-marker") return;
                    Strike();
                    throw new IOException("injected " + phase);
                };

                Action rebuild = () => db.Rebuild();
                rebuild.Should().Throw<Exception>();
                RebuildService.SimulateInstallFailure = null;

                if (during || damage == Damage.Truncated)
                {
                    Action read = () => db.GetCollection("rows").Count();
                    read.Should().Throw<LiteException>();
                    Action write = () => db.GetCollection("rows").Insert(Row(3));
                    write.Should().Throw<LiteException>();
                }
                else
                {
                    // Refused before the close: the connection still has its own file.
                    rebuild.Should().Throw<IOException>().WithMessage("*was replaced, moved or deleted while a Direct connection*");
                    AssertRows(db, 2);
                }
                File.Exists(Filename).Should().Be(damage == Damage.Replaced || damage == Damage.Truncated);
            }
            if (damage == Damage.Replaced) File.ReadAllBytes(Filename).Should().Equal(foreignBytes);
            if (damage == Damage.Truncated) new FileInfo(Filename).Length.Should().Be(0);
            File.Exists(Marker).Should().BeFalse();
        }

        [Theory]
        [InlineData("after-temp-install", null)]
        [InlineData("after-temp-install", "before-source-rollback")]
        public void The_opened_database_is_the_one_this_process_has_locked(string failure, string rollbackFailure)
        {
            using (var db = Open(null, Direct))
            {
                Seed(db, wal: true);
                Fail(failure, rollbackFailure);
                Action rebuild = () => db.Rebuild();
                rebuild.Should().Throw<IOException>();
                RebuildService.SimulateInstallFailure = null;
                AssertRows(db, 2);
                using var probe = new DatabaseFileLock(Filename, true, false, admission: true);
                probe.Conflicts(DatabaseFileLock.Admission).Should().BeTrue("another process must be refused");
            }
            using (var probe = new DatabaseFileLock(Filename, true, false, admission: true))
                probe.Conflicts(DatabaseFileLock.Admission).Should().BeFalse();
            AssertCold(null, 2);
        }

        [Fact]
        public void A_core_stopped_while_the_rebuild_waits_is_not_opened_again()
        {
            using (var db = Open(null, Direct))
            {
                Seed(db, wal: true);
                var host = DirectProcessHost.Attach(new EngineSettings { Filename = Filename });
                // After the check at the start of the call, before the rebuild has the files to itself.
                DirectProcessHost.BeforeMaintenance = _ =>
                {
                    DirectProcessHost.BeforeMaintenance = null;
                    host.Engine.StopHost(new IOException("device failure"));
                    host.Release((DirectFacadeLifetime)null);
                };
                try
                {
                    Action rebuild = () => db.Rebuild();
                    rebuild.Should().Throw<IOException>().WithMessage("*device failure*");
                }
                finally { DirectProcessHost.BeforeMaintenance = null; }
                Action use = () => db.GetCollection("rows").Count();
                use.Should().Throw<IOException>().WithMessage("*device failure*");
            }
            AssertCold(null, 2);
        }

        [Fact]
        public void A_dispose_inside_the_failing_rebuild_stays_final()
        {
            var db = Open(null, Direct);
            Seed(db, wal: true);
            RebuildService.SimulateInstallFailure = phase =>
            {
                if (phase != "after-temp-install") return;
                db.Dispose();
                throw new IOException("injected " + phase);
            };
            Action rebuild = () => db.Rebuild();
            var error = rebuild.Should().Throw<IOException>().WithMessage("injected after-temp-install").Which;
            RebuildService.SimulateInstallFailure = null;
            ReopenError(error).Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            Action use = () => db.GetCollection("rows").Count();
            use.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            WindowsFileRelease.Retry(() => new FileStream(Filename, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
            AssertCold(null, 2);
        }

        [Theory]
        [InlineData(Direct)]
        [InlineData(Shared)]
        [InlineData(SharedOneFile)]
        public void A_failure_right_after_a_transaction_handle_leaves_the_database_usable(string mode)
        {
            if (mode == SharedOneFile && !RebuildReopenState_Tests.OneFileAvailable) return;
            using (var db = Open(null, mode))
            {
                Seed(db, wal: true);
                var obstacle = Directory.CreateDirectory(FileHelper.GetLogFile(Temp));
                for (var id = 3; id < 6; id++)
                {
                    using (var transaction = db.BeginTransaction())
                    {
                        transaction.GetCollection("rows").Insert(Row(id));
                        transaction.Commit();
                    }
                    Action rebuild = () => db.Rebuild();
                    rebuild.Should().Throw<Exception>();
                    AssertRows(db, id);
                }
                obstacle.Delete();
                db.GetCollection("rows").Insert(Row(6));
            }
            AssertCold(null, 6);
        }

        [Theory]
        [InlineData(":memory:")]
        [InlineData(":temp:")]
        public void Rebuild_of_a_database_without_a_file_keeps_it(string filename)
        {
            using var db = new LiteDatabase(filename);
            db.GetCollection("rows").Insert(Row(1));
            db.Rebuild().Should().Be(0);
            db.GetCollection("rows").Insert(Row(2));
            db.GetCollection("rows").Count().Should().Be(2);
        }

        private static Exception ReopenError(Exception error) => error.Data[RebuildService.ReopenErrorDataKey]
            .Should().BeOfType<AggregateException>().Which.InnerExceptions.Should().ContainSingle().Which;

        private static void Fail(params string[] phases) => RebuildService.SimulateInstallFailure = phase =>
        {
            if (phases.Contains(phase)) throw new IOException("injected " + phase);
        };

        private LiteDatabase Open(string password, string mode) => new LiteDatabase(new ConnectionString
        {
            Filename = Filename,
            Password = password,
            Connection = mode == Direct ? ConnectionType.Direct : ConnectionType.Shared,
            SharedOneFile = mode == SharedOneFile
        });

        /// <summary>One checkpointed row and one that, with <paramref name="wal"/>, is only in the log.</summary>
        private static void Seed(LiteDatabase db, bool wal)
        {
            db.CheckpointSize = 0;
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("value");
            rows.Insert(Row(1));
            db.Checkpoint();
            rows.Insert(Row(2));
            if (!wal) db.Checkpoint();
        }

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["value"] = "row-" + id, ["payload"] = new string('x', 9000) };

        private static void AssertRows(LiteDatabase db, int count)
        {
            var rows = db.GetCollection("rows");
            rows.FindAll().Select(x => x["_id"].AsInt32).Should().Equal(Enumerable.Range(1, count));
            for (var id = 1; id <= count; id++)
                Assert.Equal<BsonValue>(Row(id), rows.FindOne(Query.EQ("value", "row-" + id)));
        }

        private void AssertCold(string password, int count)
        {
            RebuildService.SimulateInstallFailure = null;
            for (var reopen = 0; reopen < 2; reopen++)
            {
                using var db = Open(password, Direct);
                AssertRows(db, count);
            }
            File.Exists(Marker).Should().BeFalse();
        }

        private static void AssertRefused(LiteDatabase db, int code, params string[] messages)
        {
            var calls = new Action[]
            {
                () => db.GetCollection("rows").Count(),
                () => db.GetCollection("rows").Insert(Row(99)),
                () => db.BeginTrans(),
                () => db.Checkpoint(),
                () => db.Execute("SELECT $ FROM rows").ToList(),
                () => _ = db.UserVersion,
                () => db.Rebuild()
            };
            for (var i = 0; i < calls.Length; i++)
            {
                var error = calls[i].Should().Throw<LiteException>("call " + i).Which;
                error.ErrorCode.Should().Be(code, "call " + i);
                foreach (var message in messages) error.Message.Should().Contain(message, "call " + i);
            }
        }

        /// <summary>Writes the first bytes of the live data file and returns the ones they replace.</summary>
        private byte[] SwapHeader(byte[] bytes)
        {
            using var file = new FileStream(Filename, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            var previous = new byte[bytes.Length];
            file.Read(previous, 0, previous.Length).Should().Be(previous.Length);
            file.Position = 0;
            file.Write(bytes, 0, bytes.Length);
            return previous;
        }

        // Neither directories (reader slots, admission) nor the coordination files of Shared mode.
        private string[] DatabaseFiles() => Directory.GetFiles(_directory, "*.db").Select(Path.GetFileName).OrderBy(x => x).ToArray();

        private string[] Snapshot() => Directory.GetFiles(_directory, "*.db").OrderBy(x => x)
            .Select(x => Path.GetFileName(x) + ":" + Convert.ToBase64String(TempFile.ReadAllBytesShared(x))).ToArray();

        public void Dispose()
        {
            RebuildService.SimulateInstallFailure = null;
            WindowsFileRelease.DeleteDirectory(_directory);
        }
    }
}
