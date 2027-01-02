using System;
using System.IO;
using System.Linq;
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
    /// Something else acts on the files or the connection in the middle of a rebuild: a Dispose from a callback or
    /// another thread, another program that replaces the file, a holder of the locks, a failing device.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class RebuildNestedDispose_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-nested-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "data.db");
        private string Foreign => Path.Combine(_directory, "foreign.db");

        /// <summary>A directory at the path of the replacement's log makes building the replacement fail.</summary>
        private string Obstacle => Path.Combine(_directory, "data-temp-log.db");

        public RebuildNestedDispose_Tests() => Directory.CreateDirectory(_directory);

        public void Dispose()
        {
            RebuildService.SimulateInstallFailure = null;
            NativeFileSync.SimulateErrno = null;
            NativeAdmission.ReplacementStage = null;
            DatabaseFileIdentity.ChangedIdentity = null;
            WindowsFileRelease.DeleteDirectory(_directory);
        }

        /// <summary>The caller's log stream disposes the connection in each of its calls that the rebuild makes, one by one.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_dispose_in_any_call_of_the_log_stream_leaves_nothing_open(bool fails)
        {
            var call = 0;
            for (; call < 200; call++)
            {
                foreach (var file in Directory.GetFiles(_directory)) File.Delete(file);
                var log = new CallbackLog();
                using var engine = new LiteEngine(new EngineSettings { Filename = Filename, LogStream = log });
                engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
                RebuildService.SimulateInstallFailure = phase => { if (fails && phase == "after-temp-install") throw new IOException("injected " + phase); };
                log.Arm(call, engine.Dispose);
                var error = Record.Exception(() => engine.Rebuild());
                RebuildService.SimulateInstallFailure = null;
                if (!log.Disarm()) break;
                error.Should().NotBeNull("call " + call);
                RequireUnopened("call " + call);
                Action use = () => engine.Insert("rows", new[] { Row(2) }, BsonAutoId.Int32);
                use.Should().Throw<LiteException>();
            }
            call.Should().BeInRange(5, 199);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_dispose_while_the_file_is_opened_again_leaves_nothing_open(bool fails)
        {
            LiteEngine engine = null;
            var armed = false;
            var settings = new EngineSettings { Filename = Filename };
            settings.OpenValidated = () => { if (armed) { armed = false; engine.Dispose(); } };
            engine = new LiteEngine(settings);
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            if (fails) Directory.CreateDirectory(Obstacle);
            armed = true;
            var error = Record.Exception(() => engine.Rebuild());
            error.Should().NotBeNull();
            if (!fails) error.Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateReplacement);
            armed.Should().BeFalse();
            RequireUnopened(null);
            Action use = () => engine.Insert("rows", new[] { Row(2) }, BsonAutoId.Int32);
            use.Should().Throw<LiteException>();
        }

        /// <summary>
        /// A Dispose inside the rebuild, or inside a checkpoint, returns while that still writes the files. The locks must
        /// stay until it ends, or it overwrites what the next owner commits.
        /// </summary>
        [Theory]
        [InlineData("rebuild")]
        [InlineData("failing rebuild")]
        [InlineData("checkpoint")]
        public void The_next_owner_after_a_nested_dispose_keeps_its_commits(string during)
        {
            var call = 0;
            for (; call < 200; call++)
            {
                foreach (var file in Directory.GetFiles(_directory)) File.Delete(file);
                var log = new CallbackLog();
                Exception refused = null;
                Thread next = null;
                using var engine = new LiteEngine(new EngineSettings { Filename = Filename, LogStream = log });
                engine.Insert("rows", Enumerable.Range(1, 30).Select(Large), BsonAutoId.Int32);
                RebuildService.SimulateInstallFailure = phase => { if (during == "failing rebuild" && phase == "after-temp-install") throw new IOException("injected " + phase); };
                log.Arm(call, () =>
                {
                    engine.Dispose();
                    next = Start(() => refused = Record.Exception(() =>
                    {
                        using var db = new LiteDatabase(Filename);
                        db.GetCollection("next").Insert(Enumerable.Range(1, 40).Select(Large));
                    }));
                    next.Join(100);
                });
                var ended = Start(() => Record.Exception(() => { if (during == "checkpoint") engine.Checkpoint(); else engine.Rebuild(); }));
                ended.Join(30000).Should().BeTrue("call " + call);
                RebuildService.SimulateInstallFailure = null;
                if (!log.Disarm()) break;
                next.Join(30000).Should().BeTrue();
                refused.Should().BeNull("call " + call);
                using var cold = new LiteDatabase(Filename);
                cold.GetCollection("next").Count().Should().Be(40, "call " + call);
                cold.GetCollection("rows").Count().Should().BeOneOf(0, 30); // 0: only the caller's log has them
            }
            call.Should().BeInRange(5, 199);
        }

        /// <summary>A transaction handle that begins while a Dispose waits for the rebuild would make the rebuild wait for it.</summary>
        [Fact]
        public void A_handle_begun_while_a_dispose_waits_is_refused()
        {
            var engine = new LiteEngine(new EngineSettings { Filename = Filename });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("rows").Insert(Row(1));
            Exception handle = null;
            Thread dispose = null;
            var left = -1;
            engine.SimulateBeforeExclusiveAdmission = () =>
            {
                engine.SimulateBeforeExclusiveAdmission = null;
                dispose = Start(engine.Dispose);
                SpinWait.SpinUntil(() => (dispose.ThreadState & ThreadState.WaitSleepJoin) != 0 && engine.HandleMonitor.HandlesRefused, 30000).Should().BeTrue();
                Start(() => handle = Record.Exception(() => 
                {
                    using var transaction = db.BeginTransaction();
                    transaction.GetCollection("rows").Insert(Row(2));
                })).Join(30000).Should().BeTrue();
                left = engine.GetMonitor().Transactions.Count;
            };
            Record.Exception(() => engine.Rebuild());
            dispose.Join(30000).Should().BeTrue();
            handle.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            left.Should().Be(0);
        }

        /// <summary>The locks moved to the rebuilt file, and then another program put its own file at the path.</summary>
        [UnixFact]
        public void A_file_put_at_the_path_after_the_installation_is_not_opened()
        {
            var bytes = CreateForeign();
            using (var db = new LiteDatabase(Filename))
            {
                db.GetCollection("rows").Insert(Row(1));
                NativeAdmission.ReplacementStage = (_, stage) => { if (stage == "replacement-published") Swap(); };
                var error = Record.Exception(() => db.Rebuild());
                NativeAdmission.ReplacementStage = null;
                error.Should().BeOfType<IOException>();
                Record.Exception(() => db.GetCollection("rows").Insert(Row(2))).Should().NotBeNull();
            }
            File.ReadAllBytes(Filename).Should().Equal(bytes);
        }

        [UnixFact]
        public void A_file_put_at_the_path_during_the_close_is_not_replaced()
        {
            var bytes = CreateForeign();
            using (var db = new LiteDatabase(Filename))
            {
                db.GetCollection("rows").Insert(Row(1));
                var swapped = false;
                NativeFileSync.SimulateErrno = path =>
                {
                    if (!swapped && Path.GetFileName(path) == "data.db") { swapped = true; Swap(); }
                    return 0;
                };
                var error = Record.Exception(() => db.Rebuild());
                NativeFileSync.SimulateErrno = null;
                swapped.Should().BeTrue();
                error.Should().NotBeNull();
            }
            File.ReadAllBytes(Filename).Should().Equal(bytes);
            Directory.GetFiles(_directory, "*backup*").Should().BeEmpty();
        }

        /// <summary>The foreign file comes after the rename and before the locks move to the rebuilt file.</summary>
        [UnixTheory]
        [InlineData("direct", false)]
        [InlineData("direct", true)]
        [InlineData("shared", false)]
        [InlineData("shared", true)]
        [OneFileData("one-file", false)]
        [OneFileData("one-file", true)]
        public void A_file_put_at_the_path_during_the_installation_is_not_written(string mode, bool replacementLeftByTheUndo)
        {
            var bytes = CreateForeign();
            using (var db = new LiteDatabase(new ConnectionString
            {
                Filename = Filename, Connection = mode == "direct" ? ConnectionType.Direct : ConnectionType.Shared, SharedOneFile = mode == "one-file"
            }))
            {
                db.GetCollection("rows").Insert(Row(1));
                var swapped = false;
                RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase == "before-recovery-marker-delete" && !swapped) { swapped = true; Swap(); }
                    if (replacementLeftByTheUndo && (phase == "after-temp-install" || phase == "before-source-rollback")) throw new IOException("injected " + phase);
                };
                Record.Exception(() => db.Rebuild()).Should().NotBeNull();
                RebuildService.SimulateInstallFailure = null;
                swapped.Should().BeTrue();
                Record.Exception(() => db.GetCollection("rows").Insert(Row(2))).Should().NotBeNull();
            }
            File.ReadAllBytes(Filename).Should().Equal(bytes);
        }

        /// <summary>A holder of the locks is no file that is free again in a moment: the rebuild refuses at once.</summary>
        [UnixTheory]
        [InlineData(false)]
        [OneFileData(true)]
        public void A_rebuild_beside_another_holder_of_the_locks_installs_nothing(bool oneFile)
        {
            using var db = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Shared, SharedOneFile = oneFile });
            db.GetCollection("rows").Insert(Row(1));
            using (var peer = new DatabaseFileLock(Filename, false, false, admission: true)) // another descriptor, as in another process
            {
                peer.Lock(DatabaseFileLock.Admission, false);
                var error = Record.Exception(() => db.Rebuild());
                error.Should().BeAssignableTo<IOException>().Which.Message.Should().Contain("requires all other processes closed");
            }
            Directory.GetFiles(_directory, "*backup*").Should().BeEmpty();
            db.GetCollection("rows").Count().Should().Be(1);
        }

        /// <summary>On FAT the installed file has another ID than the replacement had, also when the undo leaves it there.</summary>
        [Fact]
        public void A_replacement_with_a_new_identity_that_stays_live_is_locked()
        {
            using var fat = AdmissionTestHooks.VolumeUnder(DatabaseFileIdentity.CanonicalPath(_directory), StorageClass.Native, "vfat");
            using var db = new LiteDatabase(Filename);
            db.GetCollection("rows").Insert(Row(1));
            RebuildService.SimulateInstallFailure = phase =>
            {
                if (phase == "after-temp-install")
                {
                    var installed = DatabaseFileIdentity.At(Filename);
                    DatabaseFileIdentity.ChangedIdentity = identity => identity == installed ? "moved-" + identity : null;
                }
                if (phase == "after-temp-install" || phase == "before-source-rollback") throw new IOException("injected " + phase);
            };
            var error = Record.Exception(() => db.Rebuild());
            RebuildService.SimulateInstallFailure = null;
            error.Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateReplacement);
            error.Data.Contains(RebuildService.ReopenErrorDataKey).Should().BeFalse();
            db.GetCollection("rows").Insert(Row(2));
            using var second = new LiteDatabase(Filename);
            second.GetCollection("rows").Count().Should().Be(2);
        }

        /// <summary>The syncs of the old file failed, but the live one is the replacement, and its syncs did not.</summary>
        [Fact]
        public void A_failed_sync_of_the_old_file_does_not_close_a_live_replacement()
        {
            using (var db = new LiteDatabase(Filename))
            {
                db.GetCollection("rows").Insert(Row(1));
                var failed = 0;
                NativeFileSync.SimulateErrno = path => Path.GetFileName(path) == "data.db" && Interlocked.Increment(ref failed) == 1 ? 5 : 0;
                RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase == "after-temp-install" || phase == "before-source-rollback") throw new IOException("injected " + phase);
                };
                var error = Record.Exception(() => db.Rebuild());
                RebuildService.SimulateInstallFailure = null;
                NativeFileSync.SimulateErrno = null;
                failed.Should().BeGreaterThan(0);
                error.Data[RebuildService.LiveStateDataKey].Should().Be(RebuildService.LiveStateReplacement);
                db.GetCollection("rows").Insert(Row(2));
            }
            using var cold = new LiteDatabase(Filename);
            cold.GetCollection("rows").Count().Should().Be(2);
        }

        /// <summary>
        /// A stream with a sync of its own, which is how every file of Windows is synced. Its flush also writes: a full
        /// disk refused that write, and nothing that was saved is in doubt.
        /// </summary>
        [Theory]
        [InlineData(unchecked((int)0x8007001F), true)] // ERROR_GEN_FAILURE
        [InlineData(unchecked((int)0x80070070), false)] // ERROR_DISK_FULL
        [InlineData(unchecked((int)0x8007050F), false)] // ERROR_DISK_QUOTA_EXCEEDED
        [InlineData(unchecked((int)0x80070027), false)] // ERROR_HANDLE_DISK_FULL
        public void A_failed_flush_of_a_file_stream_keeps_the_engine_closed_unless_the_disk_is_full(int code, bool closed)
        {
            using var log = new OwnSync(Path.Combine(_directory, "own.log"));
            using var engine = new LiteEngine(new EngineSettings { Filename = Filename, LogStream = log });
            engine.Insert("rows", new[] { Row(1) }, BsonAutoId.Int32);
            Directory.CreateDirectory(Obstacle);
            log.Failure = new IOException("injected", code);
            var error = Record.Exception(() => engine.Rebuild());
            log.Failure.Should().BeNull();
            error.Data.Contains(RebuildService.ReopenErrorDataKey).Should().Be(closed, "" + error);
        }

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id };

        private static BsonDocument Large(int id) => new BsonDocument { ["_id"] = id, ["payload"] = new string('x', 2000) };

        private byte[] CreateForeign()
        {
            using (var db = new LiteDatabase(Foreign)) db.GetCollection("other").Insert(Row(1));
            return File.ReadAllBytes(Foreign);
        }

        private void Swap()
        {
            File.Move(Filename, Filename + ".gone");
            File.Move(Foreign, Filename);
        }

        private void RequireUnopened(string because)
        {
            // On Linux an exclusive open does not notice the handles of LiteDB, which share everything.
            if (Directory.Exists("/proc/self/fd"))
                Directory.GetFiles("/proc/self/fd").Select(Target).Where(x => x.StartsWith(DatabaseFileIdentity.CanonicalPath(_directory))).Should().BeEmpty(because);
            Action open = () => WindowsFileRelease.Retry(() => new FileStream(Filename, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
            open.Should().NotThrow(because);
        }

        private static string Target(string descriptor)
        {
#if NET8_0_OR_GREATER
            try { return File.ResolveLinkTarget(descriptor, false)?.FullName ?? ""; }
            catch (IOException) { } // closed meanwhile
#endif
            return "";
        }

        private static Thread Start(Action action)
        {
            var thread = new Thread(() => action()) { IsBackground = true };
            thread.Start();
            return thread;
        }

        private sealed class OwnSync : FileStream
        {
            internal IOException Failure;
            internal OwnSync(string path) : base(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite) { }
            public override void Flush(bool flushToDisk)
            {
                base.Flush(flushToDisk);
                var failure = flushToDisk ? Interlocked.Exchange(ref Failure, null) : null;
                if (failure != null) throw failure;
            }
        }

        private sealed class CallbackLog : MemoryStream
        {
            private int _calls = -1;
            private Action _action;
            internal void Arm(int call, Action action) { _calls = call; _action = action; }
            /// <summary>Whether the call came. Later ones, as those of the Dispose, do nothing.</summary>
            internal bool Disarm()
            {
                var called = _calls < 0;
                _calls = -1;
                return called;
            }
            private void Call() { if (_calls >= 0 && _calls-- == 0) _action(); }
            public override void Flush() { Call(); base.Flush(); }
            public override long Length { get { Call(); return base.Length; } }
            public override int Read(byte[] buffer, int offset, int count) { Call(); return base.Read(buffer, offset, count); }
            public override void Write(byte[] buffer, int offset, int count) { Call(); base.Write(buffer, offset, count); }
            public override void SetLength(long value) { Call(); base.SetLength(value); }
        }
    }
}
