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
        [InlineData(SharedOneFile, false)]
        [InlineData(SharedOneFile, true)]
        public void A_refused_rebuild_keeps_the_open_transaction(string mode, bool conflictingOptions)
        {
#if !NET8_0_OR_GREATER
            if (mode == SharedOneFile) return;
#endif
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

        [Theory]
        [InlineData("data-log.db", true)]
        [InlineData("data.db", false)]
        public void Only_a_failed_device_sync_of_the_log_keeps_the_engine_closed(string file, bool closed)
        {
            using (var db = Open(Direct))
            {
                db.GetCollection("rows").Insert(Row(1));
                Directory.CreateDirectory(Obstacle);
                var failures = 0;
                NativeFileSync.SimulateErrno = path => Path.GetFileName(path) == file && Interlocked.Increment(ref failures) == 1 ? 5 : 0;
                try { Record.Exception(() => db.Rebuild()).Should().NotBeNull(); }
                finally { NativeFileSync.SimulateErrno = null; }
                failures.Should().BeGreaterThan(0);
                Directory.Delete(Obstacle);
                Action use = () => db.GetCollection("rows").Insert(Row(2));
                if (closed) use.Should().Throw<LiteException>().WithMessage("*log could not be synced*");
                else use.Should().NotThrow();
            }
            if (closed) AssertCold(null, 1);
            else AssertCold(null, 1, 2);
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
                Exception error = null;
                var rebuild = Start(() => error = Record.Exception(() => db.Rebuild()));
                SpinWait.SpinUntil(() => (rebuild.ThreadState & ThreadState.WaitSleepJoin) != 0, Limit).Should().BeTrue();
                end.Set();
                rebuild.Join(Limit).Should().BeTrue();
                writer.Join(Limit).Should().BeTrue();
                error.Should().BeOfType<IOException>().Which.Message.Should().Contain("device failure");
            }
            AssertCold(null, 1);
        }

        public static IEnumerable<object[]> Interleavings() =>
            from call in new[] { "insert", "delete", "query", "begin", "handle", "commit", "checkpoint", "pragma" }
            from reopened in new[] { false, true }
            // The files belong to the rebuild until it returned: a checkpoint waits for them.
            where !(call == "checkpoint" && reopened)
            from fails in new[] { false, true }
            select new object[] { call, reopened, fails };

        /// <summary>
        /// A call reads the engine's state, sleeps, and goes on when the rebuild has closed the engine or when it has
        /// opened it again but not published the new state. Either way the call reports a closed engine and leaves
        /// nothing behind: a transaction left in the new engine would swallow this thread's next write.
        /// </summary>
        [Theory]
        [MemberData(nameof(Interleavings))]
        public void A_call_that_slept_through_the_rebuild_is_refused_and_leaves_no_transaction(string call, bool reopened, bool fails)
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
                            case "commit": engine.AfterStateRead(); db.Commit().Should().BeFalse(); throw LiteException.EngineDisposed();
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
                if (reopened) engine.BeforeStatePublished = Wake;
                RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase != "after-temp-install") return;
                    if (!reopened) Wake();
                    if (fails) throw new IOException("injected " + phase);
                };
                var rebuild = Record.Exception(() => db.Rebuild());
                RebuildService.SimulateInstallFailure = null;
                engine.BeforeStatePublished = null;
                engine.AfterStateRead = null;
                (rebuild != null).Should().Be(fails, "" + rebuild);
                returned.Should().BeTrue();
                error.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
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
        [InlineData(SharedOneFile)]
        public void A_result_that_cannot_be_opened_is_reported_as_the_live_file(string mode)
        {
#if !NET8_0_OR_GREATER
            if (mode == SharedOneFile) return;
#endif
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

        [Fact]
        public void Without_native_admission_a_missing_file_still_refuses_the_rebuild()
        {
            if (WindowsFileRelease.IsWindows) return; // Windows keeps a file that Direct has open.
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

            public override void Flush()
            {
                var failure = Interlocked.Exchange(ref Failure, null);
                if (failure != null) throw failure;
            }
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
