#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using LiteDB.Engine;
using LiteDB.Tests.Issues;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Tests.Internals
{
    /// <summary>
    /// The system reports a failed writeback to one sync only. When a commit syncs beside a checkpoint or a Dispose, the
    /// other one can succeed on top of frames that were lost. The engine is closed in every case, then the power fails.
    /// </summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class FailedSyncBesideOthers_Tests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
        private readonly ITestOutputHelper _out;
        public FailedSyncBesideOthers_Tests(ITestOutputHelper output) => _out = output;

        private static BsonDocument Row(int id, int v) => new BsonDocument { ["_id"] = id, ["v"] = v, ["x"] = new string((char)('a' + v % 26), 20000) };
        private static object Field(object target, string name) => target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(target);
        private static LiteEngine Open(string file) => new LiteEngine(new EngineSettings { Filename = file, BypassDirectHost = true });
        private static Task<Exception> Start(Action action) => Task.Factory.StartNew(() => Record.Exception(action), TaskCreationOptions.LongRunning);

        /// <summary>Three saved rows with later versions in the log, and a reader that keeps the log from being emptied.</summary>
        private sealed class Database : IDisposable
        {
            private readonly TempFile _file = new TempFile();
            private readonly ManualResetEventSlim _readerEnds = new ManualResetEventSlim();
            private readonly Task _reader;
            internal readonly LiteEngine Engine;
            internal readonly LiteDatabase Db;
            internal readonly EngineState State;
            internal readonly LinuxFileCache Data, Log;
            internal string Path => NativeFileSyncCollection.CanonicalPath(_file.Filename);
            internal string LogPath => NativeFileSyncCollection.LogPath(_file.Filename);

            internal Database(bool freeSlots)
            {
                Engine = Open(Path);
                Db = new LiteDatabase(Engine, disposeOnClose: false);
                State = (EngineState)Field(Engine, "_state");
                var rows = Db.GetCollection("rows");
                for (var i = 1; i <= 3; i++) rows.Insert(Row(i, 0));
                using var ready = new ManualResetEventSlim();
                _reader = Start(() =>
                {
                    using var reader = Engine.Query("rows", new Query());
                    reader.Read();
                    ready.Set();
                    _readerEnds.Wait(Bound * 3);
                });
                Assert.True(ready.Wait(Bound));
                if (freeSlots)
                {
                    for (var v = 1; v <= 3; v++) for (var i = 1; i <= 3; i++) rows.Update(Row(i, v));
                    Engine.Checkpoint();
                }
                for (var v = 4; v <= 6; v++) for (var i = 1; i <= 3; i++) rows.Update(Row(i, v));
                Data = new LinuxFileCache(Path);
                Log = new LinuxFileCache(LogPath);
                DiskService.WrittenAgain = (path, start, count) => (path == LogPath ? Log : path == Path ? Data : null)?.WrittenAgain(start, count);
            }

            internal bool LogSyncFailed => ((DiskService)Field(Engine, "_disk")).LogSyncFailed;

            internal Task<Exception> Commit() => Start(() => Db.GetCollection("rows").Insert(Row(4, 0)));

            /// <summary>Closes the engine; what a database finds on the device after that.</summary>
            internal string AfterPowerLoss()
            {
                _readerEnds.Set();
                Engine.Dispose();
                using var after = new TempFile();
                File.WriteAllBytes(after.Filename, Data.AfterPowerLoss());
                File.WriteAllBytes(NativeFileSyncCollection.LogPath(after.Filename), Log.AfterPowerLoss());
                using var db = new LiteDatabase(Open(after.Filename));
                return string.Join(",", db.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32 + ":" + x["v"].AsInt32));
            }

            public void Dispose()
            {
                NativeFileSync.SimulateErrno = null;
                DiskService.WrittenAgain = null;
                State.AtCrashPoint = null;
                State.CheckpointStage = null;
                _readerEnds.Set();
                Engine.Dispose();
                _reader.Wait(Bound);
                _file.Dispose();
            }
        }

        /// <summary>The commit's sync got the error, but the engine does not know it yet when the checkpoint has synced.</summary>
        [Theory]
        [InlineData(false)] // control: no checkpoint
        [InlineData(true)]
        public void A_checkpoint_does_not_build_on_the_lost_frames_of_a_running_commit(bool checkpoint)
        {
            using var database = new Database(freeSlots: true);
            using var failed = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            using var beside = new ManualResetEventSlim();
            var syncs = 0;
            NativeFileSync.SimulateErrno = path =>
            {
                if (path == database.Path) return database.Data.Sync();
                if (path != database.LogPath) return 0;
                if (Interlocked.Increment(ref syncs) != 1)
                {
                    beside.Set();
                    return database.Log.Sync();
                }
                database.Log.Writeback(fail: true);
                var error = database.Log.Report();
                failed.Set();
                go.Wait(Bound);
                return error;
            };
            var commit = database.Commit();
            Assert.True(failed.Wait(Bound));
            var other = checkpoint ? Start(() => database.Engine.Checkpoint()) : null;
            if (checkpoint)
            {
                Assert.True(beside.Wait(Bound));
                other.Wait(200);
            }
            go.Set();
            Assert.True(commit.Wait(Bound) && other?.Wait(Bound) != false);
            _out.WriteLine($"commit: {commit.Result?.Message}; checkpoint: {other?.Result?.Message}; syncs {syncs}");
            Assert.NotNull(commit.Result);
            Assert.StartsWith("1:6,2:6,3:6", database.AfterPowerLoss());
            Assert.Equal(checkpoint, other?.Result != null);
        }

        /// <summary>
        /// The commit's sync begins only after the checkpoint has synced the same frames, and gets the error of what the
        /// checkpoint has written since.
        /// </summary>
        [Fact]
        public void A_checkpoint_hears_of_the_error_that_a_late_sync_of_a_commit_gets()
        {
            using var database = new Database(freeSlots: false);
            using var paused = new ManualResetEventSlim();
            using var written = new ManualResetEventSlim();
            var committer = 0;
            database.State.AtCrashPoint = point =>
            {
                if (point != "wal-before-durable-flush") return;
                committer = Environment.CurrentManagedThreadId;
                paused.Set();
                written.Wait(Bound);
            };
            database.State.CheckpointStage = stage => { if (stage == "retirement-after-record-write") written.Set(); };
            NativeFileSync.SimulateErrno = path =>
            {
                if (path == database.Path) return database.Data.Sync();
                if (path != database.LogPath) return 0;
                if (Environment.CurrentManagedThreadId == committer)
                {
                    database.Log.Writeback(fail: true);
                    return database.Log.Report();
                }
                if (written.IsSet) SpinWait.SpinUntil(() => database.LogSyncFailed, Bound);
                return database.Log.Sync();
            };
            var commit = database.Commit();
            Assert.True(paused.Wait(Bound));
            var checkpoint = Record.Exception(() => database.Engine.Checkpoint());
            Assert.True(commit.Wait(Bound));
            _out.WriteLine($"commit: {commit.Result?.Message}; checkpoint: {checkpoint?.Message}");
            Assert.True(written.IsSet);
            Assert.NotNull(checkpoint);
            Assert.IsAssignableFrom<IOException>(checkpoint);
            Assert.StartsWith("1:6,2:6,3:6", database.AfterPowerLoss());
        }

        /// <summary>Both syncs cover the frames of the commit, and the other one gets the error.</summary>
        [Theory]
        [InlineData(false)] // control: a checkpoint, whose error stops the engine
        [InlineData(true)]  // the checkpoint of a Dispose: a closing engine records no stop
        public void A_commit_whose_error_another_sync_got_is_not_reported_as_saved(bool dispose)
        {
            using var database = new Database(freeSlots: true);
            using var running = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            var syncs = 0;
            NativeFileSync.SimulateErrno = path =>
            {
                if (path == database.Path) return database.Data.Sync();
                if (path != database.LogPath) return 0;
                if (Interlocked.Increment(ref syncs) == 1)
                {
                    running.Set();
                    go.Wait(Bound);
                    return database.Log.Report();
                }
                database.Log.Writeback(fail: !go.IsSet);
                var error = database.Log.Report();
                go.Set();
                return error;
            };
            var commit = database.Commit();
            Assert.True(running.Wait(Bound));
            var other = Record.Exception(() => { if (dispose) database.Engine.Dispose(); else database.Engine.Checkpoint(); });
            Assert.True(commit.Wait(Bound));
            _out.WriteLine($"commit: {commit.Result?.Message}; other: {other?.Message}; syncs {syncs}");
            Assert.True(syncs > 1);
            Assert.NotNull(commit.Result);
            Assert.StartsWith("1:6,2:6,3:6", database.AfterPowerLoss());
        }
    }
}
#endif
