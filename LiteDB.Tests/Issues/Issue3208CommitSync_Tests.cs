using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// The last database of a file closes while commits write and sync, and no I/O fails. A commit whose sync
    /// succeeds is a success. Any other ends with the error of a closed database, which says whether the
    /// document can have been saved. An IOException would report a disk error that never happened.
    /// </summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class Issue3208CommitSync_Tests : IDisposable
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
        private readonly TempFile _file = new TempFile();
        private readonly TestEngines _engines = new TestEngines();

        public void Dispose()
        {
            _engines.Dispose();
            _file.Dispose();
        }

        [Theory]
        [InlineData(null, "autocommit")]
        [InlineData(null, "transaction")]
        [InlineData("secret", "autocommit")]
        [InlineData("secret", "transaction")]
        public void Each_commit_beside_the_last_Dispose_says_what_became_of_it(string password, string kind)
        {
            // No pause and no injected error: only two threads. The close comes after another count of commits
            // each time, and at another moment of a commit by itself.
            const int writers = 2;
            var id = 0;
            var saved = new HashSet<int>();
            var lost = new HashSet<int>();
            for (var round = 1; round <= 25; round++)
            {
                var engine = this.Open(password);
                using var enough = new CountdownEvent(round);
                var ends = Enumerable.Range(0, writers).Select(_ => Start(() =>
                {
                    while (true)
                    {
                        var mine = Interlocked.Increment(ref id);
                        var error = Record.Exception(() => Insert(engine, kind, mine));
                        if (error != null) return (Id: mine, Error: error);
                        lock (saved) saved.Add(mine);
                        lock (enough) if (!enough.IsSet) enough.Signal();
                    }
                })).ToArray();
                enough.Wait(Bound).Should().BeTrue();
                engine.Dispose();
                Task.WaitAll(ends, Bound).Should().BeTrue();

                foreach (var (mine, error) in ends.Select(x => x.Result))
                {
                    var closed = error.Should().BeOfType<LiteException>("no I/O failed: " + error).Subject;
                    closed.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
                    if (!closed.Message.Contains("while a commit was running")) lost.Add(mine);
                }
            }

            var found = this.Saved(password);
            found.Should().Contain(saved, "their commits were reported as saved");
            found.Should().NotIntersectWith(lost, "their error does not mention a commit, so they can be repeated");
        }

#if (DEBUG || TESTING) && NET8_0_OR_GREATER // elsewhere a commit syncs while it holds the log, so nothing gets in between
        public static IEnumerable<object[]> Moments() =>
            from moment in new[] { "wal-before-batch-flush", "wal-before-durable-flush", "syncing", "wal-after-durable-flush" }
            from kind in new[] { "autocommit", "transaction", "new collection" }
            from waiting in new[] { false, true }
            // Such a commit holds the header, and the first step the log: no other can get behind it.
            where !waiting || (kind != "new collection" && moment != "wal-before-batch-flush")
            select new object[] { moment, kind, waiting };

        [Theory]
        [MemberData(nameof(Moments))]
        public void The_sync_decides_what_a_commit_under_the_last_Dispose_reports(string moment, string kind, bool waiting)
        {
            var synced = moment == "syncing" || moment == "wal-after-durable-flush";
            // The close can sync the log before it waits, unless a commit holds the log or the header, or syncs.
            var closeSyncs = kind != "new collection" && (moment == "wal-before-durable-flush" || moment == "wal-after-durable-flush");
            var engine = this.Open(null);
            Insert(engine, kind, 1);
            Insert(engine, "autocommit", 1, "other");
            var first = kind == "new collection" ? "new" : "rows";
            var state = State(engine);
            var log = NativeFileSyncCollection.LogPath(_file.Filename);
            using var paused = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            void Pause()
            {
                if (paused.IsSet) return;
                paused.Set();
                go.Wait(Bound);
            }
            using var second = new ManualResetEventSlim();
            state.AtCrashPoint = point =>
            {
                if (point == "wal-after-index-confirmation" && paused.IsSet) second.Set();
                if (point == moment) Pause();
            };
            if (moment == "syncing") NativeFileSync.SimulateErrno = path =>
            {
                if (path == log) Pause();
                return 0;
            };
            try
            {
                var commits = new List<Task<Exception>> { Start(() => Record.Exception(() => Insert(engine, kind, 2, first))) };
                paused.Wait(Bound).Should().BeTrue();
                if (waiting)
                {
                    // In the log as well, but that sync does not cover it: only one of the close does.
                    commits.Add(Start(() => Record.Exception(() => Insert(engine, "autocommit", 3, "other"))));
                    second.Wait(Bound).Should().BeTrue();
                }
                using var closing = new ManualResetEventSlim();
                // A commit that holds the log or the header keeps the close at its first step. A running device sync does so
                // too: the checkpoint must know whether it failed before it builds on the log.
                state.CloseBegun = () => { if (moment == "wal-before-batch-flush" || moment == "syncing" || kind == "new collection") closing.Set(); };
                state.CheckpointOutcome = _ => { if (state.Disposed) closing.Set(); };
                var close = Start(() => Record.Exception(engine.Dispose));
                closing.Wait(Bound).Should().BeTrue("the close does its checkpoint before it waits for the sync");
                go.Set();
                close.Wait(Bound).Should().BeTrue();
                Task.WaitAll(commits.ToArray<Task>(), Bound).Should().BeTrue();

                close.Result.Should().BeNull();
                if (synced || closeSyncs) commits[0].Result.Should().BeNull("the document is on the device");
                if (closeSyncs) commits.Should().OnlyContain(commit => commit.Result == null);
                else foreach (var commit in commits.Skip(synced ? 1 : 0)) commit.Result.Should().BeOfType<LiteException>()
                    .Which.Message.Should().Contain("while a commit was running");
            }
            finally
            {
                go.Set();
                NativeFileSync.SimulateErrno = null;
            }
            this.Saved(null).Should().Contain(1);
            if (synced || closeSyncs) this.Saved(null, first).Should().Contain(2);
            if (waiting && closeSyncs) this.Saved(null, "other").Should().Contain(3);
        }

        [Fact]
        public void A_sync_under_the_last_Dispose_saves_every_commit_it_covers()
        {
            // The sync of the first commit goes on until two more are in the log. One of them syncs both, and
            // the close begins during that sync, so the other one looks only afterwards.
            var engine = this.Open(null);
            Insert(engine, "autocommit", 1);
            var state = State(engine);
            var log = NativeFileSyncCollection.LogPath(_file.Filename);
            var syncs = 0;
            using var syncing = new ManualResetEventSlim();
            using var behind = new CountdownEvent(3);
            using var paused = new ManualResetEventSlim();
            using var closing = new ManualResetEventSlim();
            state.AtCrashPoint = point => { if (point == "wal-after-index-confirmation") behind.Signal(); };
            state.CloseBegun = () => closing.Set(); // its checkpoint waits for the result of the running sync
            NativeFileSync.SimulateErrno = path =>
            {
                if (path != log) return 0;
                var sync = Interlocked.Increment(ref syncs);
                if (sync == 1)
                {
                    syncing.Set();
                    behind.Wait(Bound);
                }
                if (sync == 2)
                {
                    paused.Set();
                    closing.Wait(Bound);
                }
                return 0;
            };
            try
            {
                var commits = new List<Task<Exception>> { Start(() => Record.Exception(() => Insert(engine, "autocommit", 2))) };
                syncing.Wait(Bound).Should().BeTrue();
                foreach (var id in new[] { 3, 4 }) commits.Add(Start(() => Record.Exception(() => Insert(engine, "autocommit", id))));
                paused.Wait(Bound).Should().BeTrue();
                engine.Dispose();
                closing.IsSet.Should().BeTrue();
                Task.WaitAll(commits.ToArray<Task>(), Bound).Should().BeTrue();
                commits.Select(commit => commit.Result).Should().OnlyContain(error => error == null);
            }
            finally
            {
                NativeFileSync.SimulateErrno = null;
            }
            this.Saved(null).Should().BeEquivalentTo(new[] { 1, 2, 3, 4 });
        }

        private static EngineState State(LiteEngine engine) => (EngineState)typeof(LiteEngine)
            .GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
#endif

        private static void Insert(LiteEngine engine, string kind, int id, string collection = "rows")
        {
            if (kind == "transaction") engine.BeginTrans().Should().BeTrue();
            engine.Insert(collection, new[] { new BsonDocument { ["_id"] = id } }, BsonAutoId.Int32).Should().Be(1);
            if (kind == "transaction") engine.Commit().Should().BeTrue();
        }

        private HashSet<int> Saved(string password, string collection = "rows")
        {
            using var engine = this.Open(password);
            using var reader = engine.Query(collection, new Query());
            var ids = new HashSet<int>();
            while (reader.Read()) ids.Add(reader.Current["_id"].AsInt32);
            return ids;
        }

        private LiteEngine Open(string password) =>
            _engines.Open(new EngineSettings { Filename = _file.Filename, Password = password });

        private static Task<T> Start<T>(Func<T> action) =>
            Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }
}
