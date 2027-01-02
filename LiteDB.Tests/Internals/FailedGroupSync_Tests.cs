#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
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
    /// Commits of a file database share one device sync that runs beside other work. When it fails, or another sync of the
    /// log beside it does, every frame that neither covers for sure is written again (see DiskService.UnsyncedFiles.cs).
    /// </summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class FailedGroupSync_Tests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
        private readonly ITestOutputHelper _out;
        public FailedGroupSync_Tests(ITestOutputHelper output) => _out = output;

        // The log as Linux treats it: a write makes blocks dirty; a failed writeback makes them clean
        // without storing them, and exactly one fsync of the open file reports it.
        private sealed class Model
        {
            private const int Block = 512;
            private readonly string _path;
            private byte[] _seen, _durable;
            private readonly HashSet<long> _dirty = new HashSet<long>();
            internal Model(string path) { _path = path; _seen = Read(path); _durable = (byte[])_seen.Clone(); }
            internal static byte[] Read(string path)
            {
                if (!File.Exists(path)) return Array.Empty<byte>();
                using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var bytes = new byte[f.Length];
                f.ReadExactly(bytes);
                return bytes;
            }
            internal void Rewritten(long start, int count)
            {
                lock (_dirty) for (var b = start / Block; b <= (start + count - 1) / Block; b++) _dirty.Add(b);
            }
            private void Look()
            {
                var now = Read(_path);
                for (long b = 0; b * Block < now.Length; b++)
                {
                    var at = (int)(b * Block);
                    var n = Math.Min(Block, now.Length - at);
                    if (at + n > _seen.Length || !now.AsSpan(at, n).SequenceEqual(_seen.AsSpan(at, n))) _dirty.Add(b);
                }
                _seen = now;
                Array.Resize(ref _durable, now.Length);
            }
            internal void WritebackFails() { lock (_dirty) { Look(); _dirty.Clear(); } }
            internal void Synced()
            {
                lock (_dirty)
                {
                    Look();
                    foreach (var b in _dirty.Where(b => b * Block < _seen.Length))
                        Buffer.BlockCopy(_seen, (int)(b * Block), _durable, (int)(b * Block), (int)Math.Min(Block, _seen.Length - b * Block));
                    _dirty.Clear();
                }
            }
            internal byte[] Durable { get { lock (_dirty) return (byte[])_durable.Clone(); } }
        }

        private static BsonDocument Row(int id, int v) => new BsonDocument { ["_id"] = id, ["v"] = v, ["x"] = new string((char)('a' + v % 26), 20000) };
        private static EngineState State(LiteEngine e) => (EngineState)typeof(LiteEngine).GetField("_state", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(e);
        private static LiteEngine Open(string file) => new LiteEngine(new EngineSettings { Filename = file, BypassDirectHost = true });
        private static Task<Exception> Start(Action action) => Task.Factory.StartNew(() => Record.Exception(action), TaskCreationOptions.LongRunning);

        // Reopen, one more commit that every sync covers, power loss: is that commit there?
        private void ReopenCommitPowerLoss(string file, string log, Model model)
        {
            NativeFileSync.SimulateErrno = p => { if (p == log) model.Synced(); return 0; };
            var engine = Open(file);
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                _out.WriteLine("reopened, rows: " + string.Join(",", db.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32 + ":" + x["v"].AsInt32)));
                db.GetCollection("rows").Insert(Row(100, 1)); // confirmed after a successful sync
                using var after = new TempFile();
                File.WriteAllBytes(after.Filename, Model.Read(file));
                File.WriteAllBytes(NativeFileSyncCollection.LogPath(after.Filename), model.Durable);
                NativeFileSync.SimulateErrno = null;
                DiskService.WrittenAgain = null;
                try
                {
                    using var lost = new LiteDatabase(Open(after.Filename));
                    var found = lost.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32 + ":" + x["v"].AsInt32).ToList();
                    _out.WriteLine("after power loss: " + string.Join(",", found));
                    Assert.Contains("100:1", found);
                }
                finally { engine.Dispose(); }
            }
        }

        /// <summary>A grouped sync gets the EIO; the barrier of a checkpoint that ran beside it got 0 (the error is reported once).</summary>
        [Theory]
        [InlineData(false, false)] // control: no checkpoint beside it
        [InlineData(true, false)]  // the grouped sync returns after that barrier, which waits for it
        [InlineData(true, true)]   // it returns first, and the committer waits for the log, which the checkpoint holds
        public void Barrier_succeeds_while_the_grouped_sync_fails(bool checkpoint, bool known)
        {
            using var tmp = new TempFile();
            var file = tmp.Filename; var log = NativeFileSyncCollection.LogPath(file);
            var engine = Open(file);
            try
            {
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.CheckpointSize = 0;
                var rows = db.GetCollection("rows");
                for (var i = 1; i <= 3; i++) rows.Insert(Row(i, 0));
                var model = new Model(log);
                DiskService.WrittenAgain = (p, s, c) => { if (p == log) model.Rewritten(s, c); };
                using var failed = new ManualResetEventSlim(); using var go = new ManualResetEventSlim(); using var barrier = new ManualResetEventSlim();
                var leader = 0;
                NativeFileSync.SimulateErrno = p =>
                {
                    if (p != log) return 0;
                    if (Interlocked.Exchange(ref leader, 1) != 0)
                    {
                        model.Synced();
                        if (known)
                        {
                            go.Set();
                            Assert.True(SpinWait.SpinUntil(() => LogSyncFailed(engine), Bound));
                        }
                        barrier.Set();
                        return 0;
                    }
                    model.WritebackFails();
                    failed.Set(); go.Wait(Bound);
                    return 5;
                };
                var commit = Start(() => rows.Insert(Row(4, 0)));
                Assert.True(failed.Wait(Bound));
                var beside = checkpoint ? Start(() => engine.Checkpoint()) : null;
                if (checkpoint)
                {
                    Assert.True(barrier.Wait(Bound));
                    if (!known) Assert.False(beside.Wait(200), "it does not know yet whether the log has lost frames");
                }
                go.Set();
                Assert.True(commit.Wait(Bound) && beside?.Wait(Bound) != false);
                _out.WriteLine($"commit: {commit.Result?.Message}; checkpoint: {beside?.Result?.Message ?? "ok"}");
                // It must not build on a log that has lost frames.
                Assert.Equal(checkpoint, beside?.Result != null);
                Assert.NotNull(commit.Result);
                engine.Dispose();
                ReopenCommitPowerLoss(file, log, model);
            }
            finally { NativeFileSync.SimulateErrno = null; DiskService.WrittenAgain = null; engine.Dispose(); }
        }

        // An open database with free log slots: a snapshot is pinned, later versions are overwritten and checkpointed.
        private static void SeedSlots(string file)
        {
            using var source = new TempFile();
            using var engine = Open(source.Filename);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            var rows = db.GetCollection("rows");
            for (var i = 1; i <= 3; i++) rows.Insert(Row(i, 0));
            db.GetCollection("small").Insert(new BsonDocument { ["_id"] = 1, ["v"] = 0 });
            using var ready = new ManualResetEventSlim(); using var end = new ManualResetEventSlim();
            var pin = Start(() => { using var r = engine.Query("rows", new Query()); r.Read(); ready.Set(); end.Wait(Bound); });
            Assert.True(ready.Wait(Bound));
            for (var v = 1; v <= 4; v++) for (var i = 1; i <= 3; i++) rows.Update(Row(i, v));
            engine.Checkpoint();
            // The process ends here (kill): the files stay as they are.
            File.WriteAllBytes(file, Model.Read(source.Filename));
            File.WriteAllBytes(NativeFileSyncCollection.LogPath(file), Model.Read(NativeFileSyncCollection.LogPath(source.Filename)));
            end.Set(); pin.Wait(Bound);
        }

        private static bool LogSyncFailed(LiteEngine e) =>
            ((DiskService)typeof(LiteEngine).GetField("_disk", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(e)).LogSyncFailed;

        private static int Free(LiteEngine e)
        {
            var disk = typeof(LiteEngine).GetField("_disk", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(e);
            return ((SortedSet<long>)typeof(DiskService).GetField("_freeLogPositions", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(disk)).Count;
        }

        /// <summary>The engine's first grouped sync succeeded and syncs the directory; a second commit takes free slots; its sync fails.</summary>
        [Theory]
        [InlineData(false)] // control: the second commit starts after the first returned
        [InlineData(true)]
        public void Slots_taken_before_the_first_grouped_sync_is_recorded(bool beside)
        {
            using var tmp = new TempFile();
            var file = tmp.Filename; var log = NativeFileSyncCollection.LogPath(file);
            SeedSlots(file);
            var engine = Open(file);
            var state = State(engine);
            try
            {
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.CheckpointSize = 0;
                var rows = db.GetCollection("rows");
                _out.WriteLine($"free slots at open: {Free(engine)}");
                Assert.True(Free(engine) > 6);
                var model = new Model(log);
                DiskService.WrittenAgain = (p, s, c) => { if (p == log) model.Rewritten(s, c); };
                using var dir = new ManualResetEventSlim(); using var go = new ManualResetEventSlim();
                var syncs = 0;
                NativeFileSync.SimulateErrno = p =>
                {
                    if (p != log) return 0;
                    if (Interlocked.Increment(ref syncs) == 2) { model.WritebackFails(); return 5; }
                    model.Synced(); return 0;
                };
                NativeFileSync.SimulateDirectoryErrno = p => { dir.Set(); if (beside) go.Wait(Bound); return 0; };
                // One page, so only the appended confirmation: it takes no free slot, so nothing proves the log before its sync.
                var first = Start(() => db.GetCollection("small").Update(new BsonDocument { ["_id"] = 1, ["v"] = 1 }));
                Assert.True(dir.Wait(Bound));
                if (!beside) Assert.True(first.Wait(Bound));
                using var appended = new ManualResetEventSlim();
                state.AtCrashPoint = p => { if (p == "wal-after-index-confirmation") appended.Set(); };
                var before = Free(engine);
                var second = Start(() => rows.Update(Row(2, 9)));
                Assert.True(appended.Wait(Bound));
                _out.WriteLine($"slots taken by the second commit: {before - Free(engine)}, syncs so far {syncs}");
                Assert.True(before - Free(engine) > 0);
                go.Set();
                Assert.True(second.Wait(Bound) && first.Wait(Bound));
                _out.WriteLine($"first: {first.Result?.Message ?? "ok"}; second: {second.Result?.Message ?? "ok"}");
                Assert.Null(first.Result); Assert.NotNull(second.Result);
                NativeFileSync.SimulateDirectoryErrno = null; state.AtCrashPoint = null;
                engine.Dispose();
                ReopenCommitPowerLoss(file, log, model);
            }
            finally { NativeFileSync.SimulateErrno = null; NativeFileSync.SimulateDirectoryErrno = null; DiskService.WrittenAgain = null; state.AtCrashPoint = null; engine.Dispose(); }
        }

        /// <summary>
        /// The engine's first grouped sync gets the EIO, while the sync that proves the log for a second commit, which wants
        /// free slots, gets 0: that success proves nothing until the grouped sync ends.
        /// </summary>
        [Fact]
        public void Proof_for_free_slots_succeeds_while_the_grouped_sync_fails()
        {
            using var tmp = new TempFile();
            var file = tmp.Filename; var log = NativeFileSyncCollection.LogPath(file);
            SeedSlots(file);
            var engine = Open(file);
            try
            {
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.CheckpointSize = 0;
                var free = Free(engine);
                Assert.True(free > 6);
                var model = new Model(log);
                DiskService.WrittenAgain = (p, s, c) => { if (p == log) model.Rewritten(s, c); };
                using var failed = new ManualResetEventSlim(); using var go = new ManualResetEventSlim(); using var proof = new ManualResetEventSlim();
                var syncs = 0;
                NativeFileSync.SimulateErrno = p =>
                {
                    if (p != log) return 0;
                    if (Interlocked.Increment(ref syncs) != 1) { model.Synced(); proof.Set(); return 0; }
                    model.WritebackFails();
                    failed.Set(); go.Wait(Bound);
                    return 5;
                };
                // One page, so only the appended confirmation: it takes no free slot.
                var first = Start(() => db.GetCollection("small").Update(new BsonDocument { ["_id"] = 1, ["v"] = 1 }));
                Assert.True(failed.Wait(Bound));
                var second = Start(() => db.GetCollection("rows").Update(Row(2, 9)));
                Assert.True(proof.Wait(Bound));
                Assert.False(second.Wait(200));
                Assert.Equal(free, Free(engine));
                go.Set();
                Assert.True(first.Wait(Bound) && second.Wait(Bound));
                Assert.NotNull(first.Result); Assert.NotNull(second.Result);
                engine.Dispose();
                ReopenCommitPowerLoss(file, log, model);
            }
            finally { NativeFileSync.SimulateErrno = null; DiskService.WrittenAgain = null; engine.Dispose(); }
        }

        /// <summary>A barrier gets the EIO of frames that a grouped sync beside it covers; the grouped sync gets 0.</summary>
        [Theory]
        [InlineData(false)] // control: the grouped sync gets the EIO, no barrier beside it
        [InlineData(true)]
        public void Barrier_fails_for_slots_that_a_grouped_sync_covers(bool barrierReports)
        {
            using var tmp = new TempFile();
            var file = tmp.Filename; var log = NativeFileSyncCollection.LogPath(file);
            SeedSlots(file);
            var engine = Open(file);
            var state = State(engine);
            try
            {
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.CheckpointSize = 0;
                var rows = db.GetCollection("rows");
                rows.Update(Row(1, 8));
                var model = new Model(log);
                DiskService.WrittenAgain = (p, s, c) => { if (p == log) model.Rewritten(s, c); };
                using var synced = new ManualResetEventSlim(); using var reported = new ManualResetEventSlim();
                var syncs = 0;
                NativeFileSync.SimulateErrno = p =>
                {
                    if (p != log) return 0;
                    switch (Interlocked.Increment(ref syncs))
                    {
                        case 1 when barrierReports: synced.Set(); reported.Wait(Bound); return 0;
                        case 1: model.WritebackFails(); return 5;
                        case 2 when barrierReports: model.WritebackFails(); reported.Set(); return 5;
                        default: model.Synced(); return 0;
                    }
                };
                if (barrierReports) state.AtCrashPoint = p =>
                {
                    if (p != "wal-after-durable-flush" || !reported.IsSet) return;
                    SpinWait.SpinUntil(() => state.Stopped, Bound); // the barrier's thread holds the writer lock until then
                };
                var before = Free(engine);
                var commit = Start(() => rows.Update(Row(2, 9)));
                if (barrierReports)
                {
                    Assert.True(synced.Wait(Bound));
                    var cp = Record.Exception(() => engine.Checkpoint());
                    _out.WriteLine($"checkpoint: {cp?.Message}");
                    Assert.NotNull(cp);
                }
                Assert.True(commit.Wait(Bound));
                _out.WriteLine($"slots taken: {before - Free(engine)}; commit: {commit.Result?.Message}");
                Assert.True(before - Free(engine) > 0);
                Assert.NotNull(commit.Result);
                state.AtCrashPoint = null;
                engine.Dispose();
                ReopenCommitPowerLoss(file, log, model);
            }
            finally { NativeFileSync.SimulateErrno = null; DiskService.WrittenAgain = null; state.AtCrashPoint = null; engine.Dispose(); }
        }
    }
}
#endif
