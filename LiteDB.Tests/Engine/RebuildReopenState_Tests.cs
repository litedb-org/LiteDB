using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Direct;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// #1958: what a rebuild that is refused, fails or succeeds does to the calls and transactions beside it, and
    /// what it takes for the engine to open the files again. The outcomes on disk are in <see cref="RebuildFailureReopen_Tests"/>.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class RebuildReopenState_Tests : IDisposable
    {
        private const string Direct = "direct", Shared = "shared", SharedOneFile = "shared-one-file";
        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-1958-state-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "data.db");
#if NET8_0_OR_GREATER
        internal static bool OneFileAvailable => SharedMemoryAuthority.IsPlatformQualified;
#else
        internal static bool OneFileAvailable => false;
#endif
        private string Obstacle => FileHelper.GetLogFile(FileHelper.GetSuffixFile(Filename, "-temp", false));

        public RebuildReopenState_Tests() => Directory.CreateDirectory(_directory);

        public void Dispose()
        {
            RebuildService.SimulateInstallFailure = null;
            DirectProcessHost.BeforeMaintenance = null;
            WindowsFileRelease.DeleteDirectory(_directory);
        }

        /// <summary>The handle leaves a Shared connection's engine open for a moment; the transaction runs in it.</summary>
        [Theory]
        [InlineData(Direct, false)]
        [InlineData(Direct, true)]
        [InlineData(Shared, false)]
        [InlineData(Shared, true)]
        [OneFileData(SharedOneFile, false)]
        [OneFileData(SharedOneFile, true)]
        public void A_refused_rebuild_keeps_the_open_transaction(string mode, bool conflictingOptions)
        {
            using (var db = Open(mode))
            {
                using (var handle = db.BeginTransaction())
                {
                    handle.GetCollection("rows").Insert(Row(1));
                    handle.Commit();
                }
                db.BeginTrans().Should().BeTrue();
                db.GetCollection("rows").Insert(Row(2));
                Action rebuild = () => db.Rebuild(conflictingOptions ? new RebuildOptions { Password = "x", RemovePassword = true } : null);
                rebuild.Should().Throw<Exception>();
                db.GetCollection("rows").Insert(Row(3));
                db.Commit().Should().BeTrue("the refused rebuild did not touch the transaction");
                Ids(db).Should().Equal(1, 2, 3);
            }
            AssertCold(null, 1, 2, 3);
        }

        /// <summary>
        /// The log is flushed by the checkpoint of the close. Frames whose sync failed may be in the cache only:
        /// reading them back proves nothing. A full disk refuses the write, and the log keeps what it had.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_log_that_could_not_be_synced_is_not_opened_again_but_one_on_a_full_disk_is(bool diskFull)
        {
            var log = new FailingLog();
            using (var engine = new LiteEngine(new EngineSettings { Filename = Filename, LogStream = log }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.GetCollection("rows").Insert(Row(1));
                Directory.CreateDirectory(Obstacle);
                var windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                log.Failure = new IOException("injected log failure", diskFull ? windows ? unchecked((int)0x80070070) : 28 : unchecked((int)0x8007001F));
                var error = Record.Exception(() => db.Rebuild());
                log.Failure.Should().BeNull("the close checkpoint must have met the failure");
                error.Should().NotBeNull();
                error.Data.Contains(RebuildService.ReopenErrorDataKey).Should().Be(!diskFull);
                Action use = () => db.GetCollection("rows").Insert(Row(2));
                if (diskFull) use.Should().NotThrow();
                else use.Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.ENGINE_DISPOSED && x.Message.Contains("injected log failure"));
                if (diskFull) Ids(db).Should().Equal(1, 2);
            }
        }

        /// <summary>
        /// The close checkpoint syncs the data file twice: its pages, then the header with the salt of the next log.
        /// Commits that follow a lost header would be ignored by the next recovery.
        /// </summary>
        [Theory]
        [InlineData("data-log.db", 1, 5)]
        [InlineData("data-log.db", 1, 28)]
        [InlineData("data.db", 1, 5)]
        [InlineData("data.db", 2, 5)]
        public void A_failed_device_sync_in_the_close_keeps_the_engine_closed(string file, int which, int errno)
        {
            using (var db = Open(Direct))
            {
                db.GetCollection("rows").Insert(Row(1));
                Directory.CreateDirectory(Obstacle);
                var syncs = 0;
                NativeFileSync.SimulateErrno = path => Path.GetFileName(path) == file && Interlocked.Increment(ref syncs) == which ? errno : 0;
                try { Record.Exception(() => db.Rebuild()).Should().NotBeNull(); }
                finally { NativeFileSync.SimulateErrno = null; }
                syncs.Should().BeGreaterOrEqualTo(which);
                Directory.Delete(Obstacle);
                Action use = () => db.GetCollection("rows").Insert(Row(2));
                use.Should().Throw<LiteException>().WithMessage("*files could not be synced*");
            }
            AssertCold(null, 1);
        }

        /// <summary>A failed commit of the transaction it waits for, or a failure elsewhere, which ends that transaction.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_rebuild_that_waits_in_an_engine_which_a_failure_stops_reports_that_failure(bool commit)
        {
            using (var engine = new LiteEngine(new EngineSettings { Filename = Filename }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.GetCollection("rows").Insert(Row(1));
                using var begun = new ManualResetEventSlim();
                using var end = new ManualResetEventSlim();
                var writer = Start(() =>
                {
                    db.BeginTrans();
                    db.GetCollection("rows").Insert(Row(2));
                    begun.Set();
                    end.Wait(Limit);
                    if (!commit) engine.StopHost(new IOException("device failure"));
                    else
                    {
                        engine.SimulateDiskWriteFail = _ => throw new IOException("device failure");
                        Record.Exception(() => db.Commit());
                    }
                });
                begun.Wait(Limit).Should().BeTrue();
                using var waits = new ManualResetEventSlim();
                engine.SimulateBeforeExclusiveAdmission = waits.Set;
                Exception error = null;
                var rebuild = Start(() => error = Record.Exception(() => db.Rebuild()));
                waits.Wait(Limit).Should().BeTrue();
                SpinWait.SpinUntil(() => (rebuild.ThreadState & ThreadState.WaitSleepJoin) != 0, Limit).Should().BeTrue();
                end.Set();
                rebuild.Join(Limit).Should().BeTrue();
                writer.Join(Limit).Should().BeTrue();
                error.Should().BeOfType<IOException>().Which.Message.Should().Contain("device failure");
                Action use = () => db.GetCollection("rows").Insert(Row(3));
                use.Should().Throw<IOException>().WithMessage("*device failure*");
            }
            AssertCold(null, 1);
        }

        public static IEnumerable<object[]> Interleavings() =>
            from call in new[] { "insert", "delete", "query", "begin", "handle", "commit", "checkpoint", "pragma" }
            from moment in (Moment[])Enum.GetValues(typeof(Moment))
            // The files belong to the rebuild until it returned: a checkpoint waits for them.
            where !(call == "checkpoint" && moment == Moment.Reopened)
            from fails in new[] { false, true }
            select new object[] { call, moment, fails };

        public enum Moment { Closed, Reopened, Returned }

        /// <summary>
        /// A call reads the engine's state, sleeps, and goes on when the rebuild has closed the engine, when it has
        /// opened it again but not published the new state, or when it returned. Each time the call reports a closed engine and leaves
        /// nothing behind: a transaction left in the new engine would swallow this thread's next write.
        /// </summary>
        [Theory]
        [MemberData(nameof(Interleavings))]
        public void A_call_that_slept_through_the_rebuild_is_refused_and_leaves_no_transaction(string call, Moment moment, bool fails)
        {
            using (var engine = new LiteEngine(new EngineSettings { Filename = Filename }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var rows = db.GetCollection("rows");
                rows.Insert(Row(1));
                using var asleep = new ManualResetEventSlim();
                using var wake = new ManualResetEventSlim();
                using var refused = new ManualResetEventSlim();
                using var again = new ManualResetEventSlim();
                Exception error = null, next = null;
                bool? committed = null;
                Thread caller = null;
                engine.AfterStateRead = () =>
                {
                    if (Thread.CurrentThread != caller || asleep.IsSet) return;
                    asleep.Set();
                    wake.Wait(Limit);
                };
                caller = new Thread(() =>
                {
                    error = Record.Exception(() =>
                    {
                        switch (call)
                        {
                            case "insert": rows.Insert(Row(50)); break;
                            case "delete": rows.DeleteMany("_id > 0"); break;
                            case "query": rows.FindAll().ToList(); break;
                            case "begin": db.BeginTrans(); break;
                            case "handle": db.BeginTransaction(); break;
                            case "commit": committed = db.Commit(); break;
                            case "checkpoint": db.Checkpoint(); break;
                            case "pragma": db.UserVersion = 5; break;
                        }
                    });
                    refused.Set();
                    again.Wait(Limit);
                    next = Record.Exception(() => rows.Insert(Row(2)));
                }) { IsBackground = true };
                caller.Start();
                asleep.Wait(Limit).Should().BeTrue();

                var returned = false;
                void Wake() { wake.Set(); returned = refused.Wait(Limit); }
                if (moment == Moment.Reopened) engine.BeforeStatePublished = Wake;
                RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase != "after-temp-install") return;
                    if (moment == Moment.Closed) Wake();
                    if (fails) throw new IOException("injected " + phase);
                };
                var rebuild = Record.Exception(() => db.Rebuild());
                RebuildService.SimulateInstallFailure = null;
                if (moment == Moment.Returned) Wake();
                engine.BeforeStatePublished = null;
                engine.AfterStateRead = null;
                (rebuild != null).Should().Be(fails, "" + rebuild);
                returned.Should().BeTrue();
                // In an engine that is open again, "this thread has no transaction" is the right answer to a Commit.
                // A checkpoint and a pragma only look at the thread's transactions there, and then run in the new engine.
                if (moment != Moment.Closed && call == "commit") committed.Should().BeFalse();
                else if (moment == Moment.Returned && (call == "checkpoint" || call == "pragma")) error.Should().BeNull();
                else error.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
                engine.GetMonitor().Transactions.Should().BeEmpty();

                again.Set();
                caller.Join(Limit).Should().BeTrue();
                next.Should().BeNull();
                rows.Insert(Row(3));
                db.Rebuild();
                Ids(db).Should().Equal(1, 2, 3);
            }
            AssertCold(null, 1, 2, 3);
        }

        /// <summary>A Dispose waits for the rebuild. The rebuild's new services must refuse calls as the old ones did.</summary>
        [Fact]
        public void A_dispose_that_waits_for_the_rebuild_already_refuses_other_calls()
        {
            var engine = new LiteEngine(new EngineSettings { Filename = Filename });
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            Thread dispose = null;
            RebuildService.SimulateInstallFailure = phase =>
            {
                if (phase != "after-temp-install") return;
                dispose = Start(engine.Dispose);
                SpinWait.SpinUntil(() => (dispose.ThreadState & ThreadState.WaitSleepJoin) != 0, Limit).Should().BeTrue();
            };
            Exception write = null, handle = null;
            DirectProcessHost.BeforeMaintenanceRelease = _ =>
            {
                Start(() =>
                {
                    write = Record.Exception(() => engine.Insert("rows", new[] { Row(2) }, BsonAutoId.Int32));
                    handle = Record.Exception(() => { using var db = new LiteDatabase(engine, disposeOnClose: false); db.BeginTransaction().Commit(); });
                }).Join(Limit).Should().BeTrue();
            };
            try { engine.Rebuild(); }
            finally { DirectProcessHost.BeforeMaintenanceRelease = null; }
            dispose.Join(Limit).Should().BeTrue();
            write.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            handle.Should().NotBeNull();
            AssertCold(null, 1);
        }

        /// <summary>The new engine cannot be handed over: it must not stay open behind the closed connection.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_engine_that_is_opened_but_not_handed_over_is_closed_again(bool fails)
        {
            using (var engine = new LiteEngine(new EngineSettings { Filename = Filename }))
            {
                engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
                if (fails) Directory.CreateDirectory(Obstacle);
                engine.BeforeStatePublished = () => throw new InvalidOperationException("injected publication");
                Action rebuild = () => engine.Rebuild();
                rebuild.Should().Throw<Exception>();
                Action use = () => engine.GetCollectionNames();
                use.Should().Throw<LiteException>().WithMessage("*injected publication*");
                // On Windows the connection's own lock handle refuses this one until it is disposed.
                if (!WindowsFileRelease.IsWindows) using (Handle(Filename)) { }
            }
            using (Handle(Filename)) { }
            if (fails) Directory.Delete(Obstacle);
            AssertCold(null, 1);
        }

        /// <summary>
        /// The caller's log stream disposes the connection while its own rebuild runs. The locks are gone then: an
        /// engine that stayed open would write beside the next owner of the file.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_dispose_inside_the_rebuild_leaves_no_open_engine(bool fails)
        {
            var log = new FailingLog();
            var engine = new LiteEngine(new EngineSettings { Filename = Filename, LogStream = log });
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            if (fails) Directory.CreateDirectory(Obstacle);
            log.Flushing = () => { log.Flushing = null; engine.Dispose(); };
            Record.Exception(() => engine.Rebuild()).Should().NotBeNull();
            log.Flushing.Should().BeNull();
            Action use = () => engine.Insert("rows", new[] { Row(2) }, BsonAutoId.Int32);
            use.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            using (Handle(Filename)) { }
        }

        /// <summary>The second rebuild passed its first checks and waits for the files while the first one ends the engine.</summary>
        [Theory]
        [InlineData(null)]
        [InlineData("en-US/IgnoreCase")]
        public void A_waiting_rebuild_says_why_the_first_one_ended_the_engine(string collation)
        {
            using var db = Open(Direct);
            db.GetCollection("rows").Insert(Row(1));
            using var waits = new ManualResetEventSlim();
            using var ended = new ManualResetEventSlim();
            Exception second = null;
            Thread waiting = null;
            DirectProcessHost.BeforeMaintenance = _ =>
            {
                if (Thread.CurrentThread != waiting) return;
                waits.Set();
                ended.Wait(Limit);
            };
            waiting = new Thread(() => second = Record.Exception(() =>
                db.Rebuild(collation == null ? null : new RebuildOptions { Collation = new Collation(collation) }))) { IsBackground = true };
            waiting.Start();
            waits.Wait(Limit).Should().BeTrue();
            // Neither file can go back: nothing is left at the live path.
            Fail("after-temp-install", "before-candidate-republish", "before-log-rollback", "before-source-rollback", "before-recovery-marker-delete");
            Record.Exception(() => db.Rebuild()).Should().NotBeNull();
            RebuildService.SimulateInstallFailure = null;
            ended.Set();
            waiting.Join(Limit).Should().BeTrue();
            second.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.REBUILD_INCOMPLETE);
            second.Message.Should().Contain("injected after-temp-install");
        }

        /// <summary>The rebuild is done, but its result cannot be opened: the caller must learn that the password changed.</summary>
        [Theory]
        [InlineData(Direct)]
        [InlineData(Shared)]
        [OneFileData(SharedOneFile)]
        public void A_result_that_cannot_be_opened_is_reported_as_the_live_file(string mode)
        {
            var header = new byte[64];
            using (var db = Open(mode, "old"))
            {
                db.GetCollection("rows").Insert(Row(1));
                RebuildService.SimulateInstallFailure = phase => { if (phase == "after-temp-install") header = Overwrite(new byte[64]); };
                var error = Record.Exception(() => db.Rebuild(new RebuildOptions { Password = "new" }));
                RebuildService.SimulateInstallFailure = null;
                error.Should().NotBeNull();
                error.Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateReplacement);
            }
#if NET8_0_OR_GREATER
            LiteDatabase.ReleaseAllIdle();
#endif
            Overwrite(header);
            AssertCold("new", 1);
        }

        [Fact]
        public void An_emptied_result_of_a_rebuild_is_not_replaced_by_a_new_database()
        {
            using (var db = Open(Direct))
            {
                db.GetCollection("rows").Insert(Row(1));
                RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase != "before-recovery-marker-delete") return;
                    using var file = new FileStream(Filename, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    file.SetLength(0);
                };
                Action rebuild = () => db.Rebuild();
                rebuild.Should().Throw<Exception>();
                RebuildService.SimulateInstallFailure = null;
                Action use = () => db.GetCollection("rows").Count();
                use.Should().Throw<LiteException>().WithMessage("*was rebuilt*");
            }
            new FileInfo(Filename).Length.Should().Be(0);
        }

        /// <summary>A virus scanner has the new file open for a moment.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void The_reopen_waits_out_a_sharing_violation(bool fails)
        {
            var violations = 0;
            var settings = new EngineSettings { Filename = Filename };
            settings.OpenValidated = () =>
            {
                if (violations > 0 && violations-- > 0) throw new IOException("in use", unchecked((int)0x80070020));
            };
            using (var engine = new LiteEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.GetCollection("rows").Insert(Row(1));
                if (fails) Directory.CreateDirectory(Obstacle);
                violations = 2;
                (Record.Exception(() => db.Rebuild()) != null).Should().Be(fails);
                violations.Should().Be(0);
                if (fails) Directory.Delete(Obstacle);
                db.GetCollection("rows").Insert(Row(2));
                Ids(db).Should().Equal(1, 2);
            }
            AssertCold(null, 1, 2);
        }

        /// <summary>Shared mode opens its next engines with the same settings: they must be able to create a file again.</summary>
        [Fact]
        public void The_settings_only_refuse_to_create_a_file_during_the_reopen()
        {
            var settings = new EngineSettings { Filename = Filename, BypassDirectHost = true };
            var during = new List<bool>();
            settings.OpenValidated = () => during.Add(settings.ExistingFileOnly);
            using (var engine = new LiteEngine(settings))
            {
                engine.Rebuild();
                settings.ExistingFileOnly.Should().BeFalse();
                settings.OpenValidated = () => throw new InvalidOperationException("injected open");
                Action rebuild = () => engine.Rebuild();
                rebuild.Should().Throw<InvalidOperationException>();
                settings.ExistingFileOnly.Should().BeFalse();
            }
            during.Should().StartWith(false).And.EndWith(true);
        }

        [UnixFact] // Windows keeps a file that Direct has open.
        public void Without_native_admission_a_missing_file_still_refuses_the_rebuild()
        {
            using var storage = AdmissionTestHooks.UnsupportedVolume(DatabaseFileIdentity.CanonicalPath(Filename));
            using var db = new LiteDatabase(new ConnectionString { Filename = Filename, Admission = AdmissionMode.UnsafeSharedStorage });
            db.GetCollection("rows").Insert(Row(1));
            db.Checkpoint();
            File.Move(Filename, Filename + ".moved");
            Action rebuild = () => db.Rebuild();
            rebuild.Should().Throw<IOException>().WithMessage("*moved or deleted*");
            Ids(db).Should().Equal(1);
            File.Exists(Filename).Should().BeFalse();
        }

        private sealed class FailingLog : MemoryStream
        {
            internal IOException Failure;
            internal Action Flushing;

            public override void Flush()
            {
                Flushing?.Invoke();
                var failure = Interlocked.Exchange(ref Failure, null);
                if (failure != null) throw failure;
            }
        }

        /// <summary>Nobody else has the file open.</summary>
        private static FileStream Handle(string path)
        {
            FileStream file = null;
            WindowsFileRelease.Retry(() => file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
            return file;
        }

        private static Thread Start(Action action)
        {
            var thread = new Thread(() => action()) { IsBackground = true };
            thread.Start();
            return thread;
        }

        private static void Fail(params string[] phases) => RebuildService.SimulateInstallFailure = phase =>
        {
            if (phases.Contains(phase)) throw new IOException("injected " + phase);
        };

        private LiteDatabase Open(string mode, string password = null) => new LiteDatabase(new ConnectionString
        {
            Filename = Filename,
            Password = password,
            Connection = mode == Direct ? ConnectionType.Direct : ConnectionType.Shared,
            SharedOneFile = mode == SharedOneFile
        });

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["payload"] = new string('x', 5000) };

        private static int[] Ids(LiteDatabase db) => db.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).ToArray();

        /// <summary>Overwrites the start of the live data file and returns what was there.</summary>
        private byte[] Overwrite(byte[] bytes)
        {
            using var file = new FileStream(Filename, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            var previous = new byte[bytes.Length];
            file.Read(previous, 0, previous.Length).Should().Be(previous.Length);
            file.Position = 0;
            file.Write(bytes, 0, bytes.Length);
            return previous;
        }

        private void AssertCold(string password, params int[] ids)
        {
#if NET8_0_OR_GREATER
            LiteDatabase.ReleaseAllIdle();
#endif
            using var db = Open(Direct, password);
            Ids(db).Should().Equal(ids);
        }
    }
}
