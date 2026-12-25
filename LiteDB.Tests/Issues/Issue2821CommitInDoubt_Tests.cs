using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using Xunit;
using static LiteDB.Tests.Issues.Issue2821SavedCommit_Tests;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// The other side of #2821: a commit that may be lost is never reported as saved, whichever thread met the
    /// failure and whatever else happens at the same time.
    /// </summary>
    [Trait("Category", "IoSafety")]
    [Collection(NativeFileSyncCollection.Name)]
    public class Issue2821CommitInDoubt_Tests
    {
        private const int EIO = 5;
        private const int EINVAL = 22;
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

        /// <summary>Storage that cannot sync holds the commit in the system's cache only; a later sync reports it lost.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Commit_on_storage_that_cannot_sync_fails_when_a_later_sync_reports_a_failure(bool recovered)
        {
            using var file = new SeededFile(null);
            file.Seed();
            using var engine = new LiteEngine(file.Settings(durable: true));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var answer = EINVAL;
            engine.CheckpointStage = stage => answer = recovered ? 0 : EIO;
            using var sync = new SyncErrno(path => path == file.Log ? answer : 0);
            Action insert = () => db.GetCollection("rows").Insert(Row(1));
            if (recovered)
            {
                // The checkpoint could sync again, but commits do not try any more.
                insert.Should().NotThrow();
                recovered = false;
                insert = () => db.GetCollection("rows").Insert(Row(2));
            }
            insert.Should().Throw<IOException>().WithMessage("*Device sync of*");
        }

        [Theory]
        [InlineData(true, false, false)]
        [InlineData(false, false, true)]
        [InlineData(true, true, true)]
        public void Log_knows_whether_it_holds_commits_without_a_proven_sync(bool durable, bool unverified, bool unsynced)
        {
            if (unverified && Environment.OSVersion.Platform == PlatformID.Win32NT) return; // no such mode there
            using var file = new SeededFile(null);
            NativeFileSync.SimulateRuntimeSync = unverified;
            try
            {
                using var engine = new LiteEngine(file.Settings(durable));
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(Row(1));
                Unsaved().Should().Be(unsynced);
                // The first checkpoint of an engine syncs the log and then its name: that ends the doubt, if the
                // syncs report failures at all.
                engine.Checkpoint();
                Unsaved().Should().Be(unverified);
                db.GetCollection("rows").Insert(Row(2));
                Unsaved().Should().Be(unsynced);

                bool Unsaved()
                {
                    var disk = Field<DiskService>(engine, "_disk");
                    var last = Field<long>(disk, "_unsavedCommits");
                    return last != 0 && disk.MayBeLost(last);
                }
            }
            finally { NativeFileSync.SimulateRuntimeSync = false; }
        }

        /// <summary>
        /// Between the commit and its checkpoint another thread's failure stops the engine. A failed sync of the
        /// log can have lost a commit that was not synced, and damage can hide any; a call that changed nothing,
        /// or whose commit is synced, has nothing to report.
        /// </summary>
        [Theory]
        [InlineData("log-sync", false, true, true)]
        [InlineData("log-sync", true, true, false)]
        [InlineData("log-sync", false, false, false)]
        [InlineData("damage", true, true, true)]
        [InlineData("damage", true, false, false)]
        public void Failure_of_another_thread_after_the_commit(string failure, bool durable, bool changed, bool doubt)
        {
            using var file = new SeededFile(null);
            file.Seed();
            using var engine = new LiteEngine(file.Settings(durable));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(Row(1));
            var state = Field<EngineState>(engine, "_state");
            state.CheckpointDrainMilliseconds = 100;
            Exception other = null;
            var hits = 0;
            db.BeginTrans().Should().BeTrue();
            if (changed) db.GetCollection("rows").Insert(Row(2));
            else db.GetCollection("rows").Count().Should().Be(2);
            using var sync = new SyncErrno(path => path == file.Log && Volatile.Read(ref hits) > 0 ? EIO : 0);
            using (AfterCommit(() =>
            {
                hits++;
                other = failure == "log-sync" ? Record.Exception(() => engine.Checkpoint())
                    : new LiteException(LiteException.CHECKSUM_MISMATCH, "damage found by another thread");
                if (failure == "damage") state.Handle(other).Should().BeFalse();
            }))
            {
                var commit = Record.Exception(() => db.Commit());
                hits.Should().Be(1);
                other.Should().NotBeNull();
                state.Stopped.Should().BeTrue();
                if (!doubt) commit.Should().BeNull();
                else if (failure == "damage") commit.Should().BeSameAs(other);
                else commit.Should().BeAssignableTo<IOException>();
            }
        }

        /// <summary>The same when the other thread's failed sync is the one before it reuses blank slots of the log.</summary>
        [Fact]
        public void Failed_proof_of_the_log_by_another_thread_leaves_the_commit_in_doubt()
        {
            using var source = new SeededFile(null);
            using var file = new SeededFile(null);
            using (var engine = new LiteEngine(source.Settings(durable: true)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(Row(0));
                for (var pass = 0; pass < 10; pass++) db.GetCollection("other").Upsert(Enumerable.Range(0, 20).Select(Row));
                using var reader = engine.Query("other", new Query());
                OnThread(() => engine.Checkpoint());
                // A killed process: the slots that the checkpoint cleared stay in the log.
                File.WriteAllBytes(file.Filename, TempFile.ReadAllBytesShared(source.Filename));
                File.WriteAllBytes(file.Log, TempFile.ReadAllBytesShared(source.Log));
            }

            using (var engine = new LiteEngine(file.Settings(durable: false)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize.Should().Be(0);
                int hits = 0, rewritten = 0;
                Disk(engine).LogRewritten = (position, all) => rewritten++;
                Exception other = null;
                using var sync = new SyncErrno(path => path == file.Log && ++hits > 0 ? EIO : 0);
                using (AfterCommit(() => other = Record.Exception(() => db.GetCollection("other").Upsert(Enumerable.Range(0, 20).Select(Row)))))
                {
                    var row = Row(0);
                    row["text"] = new string('z', 6000);
                    Action update = () => db.GetCollection("rows").Update(row);
                    update.Should().Throw<IOException>();
                    hits.Should().Be(1);
                    rewritten.Should().BeGreaterThan(0);
                    other.Should().BeAssignableTo<IOException>();
                }
            }
        }

        /// <summary>
        /// Another thread's checkpoint copied the commit, and a later commit followed whose checkpoint failed. That
        /// one can be lost, but not the first. Without that copy, or when a reader kept the checkpoint at an older
        /// version, the first is in doubt too.
        /// </summary>
        [Theory]
        [InlineData(true, "all")]
        [InlineData(false, "all")]
        [InlineData(true, "none")]
        [InlineData(false, "none")]
        [InlineData(true, "older")]
        public void Commit_that_another_checkpoint_copied_is_saved(bool inMemory, string copied)
        {
            using var file = new SeededFile(null);
            using var data = new LimitedStream(long.MaxValue);
            Exception insert, later = null;
            using (var engine = new LiteEngine(inMemory ? new EngineSettings { DataStream = data } : file.Settings(durable: false)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 1;
                db.GetCollection("rows").Insert(new[] { Row(0), Row(9) });
                Field<EngineState>(engine, "_state").CheckpointDrainMilliseconds = 100;
                IBsonDataReader first = null, second = null;
                if (copied == "older")
                {
                    // Once the first reader ends, a checkpoint can copy up to the second one's version.
                    OnThread(() => (first = engine.Query("rows", new Query())).Read().Should().BeTrue());
                    db.GetCollection("rows").Insert(Row(8));
                    OnThread(() => (second = engine.Query("rows", new Query())).Read().Should().BeTrue());
                }
                var failing = false;
                using var sync = new SyncErrno(path => failing && path == file.Log ? EIO : 0);
                using (AfterCommit(() =>
                {
                    first?.Dispose();
                    if (copied != "none") engine.Checkpoint().Should().BeGreaterThan(0);
                    failing = true;
                    data.Limit = 0;
                    second?.Dispose();
                    later = Record.Exception(() =>
                    {
                        db.GetCollection("rows").Insert(Row(2));
                        engine.Checkpoint();
                    });
                }))
                    insert = Record.Exception(() => db.GetCollection("rows").Insert(Row(1)));
                Action next = () => db.GetCollection("rows").Count();
                next.Should().Throw<IOException>("the checkpoint of the later insert failed");
            }
            later.Should().BeAssignableTo<IOException>();
            if (copied == "all") insert.Should().BeNull();
            else insert.Should().BeAssignableTo<IOException>();
            using var reopened = inMemory ? new LiteDatabase(new MemoryStream(data.ToArray())) : file.Open(ConnectionType.Direct);
            reopened.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Contains(1).Should().Be(copied == "all" || !inMemory);
        }

        /// <summary>A failure elsewhere stops the engine while the checkpoint waits for a reader: the call names that failure.</summary>
        [Fact]
        public void Commit_in_doubt_names_the_failure_that_stopped_the_engine()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("rows").Insert(new[] { Row(0), Row(1) });
            db.CheckpointSize = 1;
            using var release = new ManualResetEventSlim();
            using var reading = new ManualResetEventSlim();
            var reader = new Thread(() => Record.Exception(() =>
            {
                using var rows = engine.Query("rows", new Query());
                rows.Read();
                reading.Set();
                release.Wait(Bound);
            }));
            reader.Start();
            reading.Wait(Bound).Should().BeTrue();
            Thread stop = null;
            var gate = Field<TransactionGate>(Field<LockService>(engine, "_locker"), "_transaction");
            Field<EngineState>(engine, "_state").CheckpointReaderWait = (int)Bound.TotalMilliseconds;
            gate.ExclusiveWaitBegun = () =>
            {
                if (stop != null) return;
                stop = new Thread(() =>
                {
                    var state = Field<EngineState>(engine, "_state");
                    var failure = new IOException("a read of another thread failed");
                    var owned = state.BeginStop(failure);
                    // The teardown takes the lock away from the waiting checkpoint before the reader's lease ends.
                    gate.Dispose();
                    state.CompleteStop(failure, owned);
                });
                stop.Start();
            };
            var insert = Record.Exception(() => db.GetCollection("rows").Insert(Row(2)));
            release.Set();
            reader.Join(Bound).Should().BeTrue();
            stop.Join(Bound).Should().BeTrue();
            insert.Should().BeOfType<IOException>().Which.Message.Should().Contain("a read of another thread failed");
        }

        /// <summary>
        /// Without the log's name in its directory, the log can be lost with every commit in it. A commit that was
        /// not synced before is in doubt after that sync fails, and no longer after both syncs succeeded.
        /// </summary>
        [Theory]
        [InlineData(null, "directory", false)]
        [InlineData("secret", "directory", false)]
        [InlineData(null, "second-log-sync", true)]
        [InlineData("secret", "second-log-sync", true)]
        public void Opted_out_commit_and_a_later_failed_sync_of_the_checkpoint(string password, string failure, bool saved)
        {
            if (failure == "directory" && Environment.OSVersion.Platform == PlatformID.Win32NT) return; // no such sync there
            using var file = new SeededFile(password);
            using (var db = file.Open(ConnectionType.Direct))
            {
                db.GetCollection("rows").Insert(Row(0));
                db.CheckpointSize = saved ? 0 : 1;
            }
            var settings = file.Settings(durable: false);
            settings.CheckpointSyncs = 4; // the modes with fewer syncs do not sync the log twice
            using (var engine = new LiteEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                // The first checkpoint of an engine syncs the log's name after its second sync, a later one has it.
                if (saved)
                {
                    db.GetCollection("rows").Insert(Row(1));
                    engine.Checkpoint();
                    db.CheckpointSize = 1;
                }
                var checkpointing = false;
                var syncs = 0;
                engine.CheckpointStage = stage => checkpointing = true;
                using (new SyncErrno(path => saved && checkpointing && path == file.Log && ++syncs == 2 ? EIO : 0))
                {
                    if (!saved) NativeFileSync.SimulateDirectoryErrno = path => { syncs++; return EIO; };
                    try
                    {
                        var insert = Record.Exception(() => db.GetCollection("rows").Insert(Row(2)));
                        syncs.Should().BeGreaterThan(0);
                        engine.StorageUncertain.Should().BeTrue();
                        if (saved) insert.Should().BeNull("the first sync covered the commit");
                        else insert.Should().BeAssignableTo<IOException>();
                    }
                    finally { NativeFileSync.SimulateDirectoryErrno = null; }
                }
            }
            if (saved) file.VerifyRows(1, 2);
            else file.VerifyRows(2);
        }

        /// <summary>
        /// The disk is full when the checkpoint writes what the log's stream still buffers, for example the padding
        /// of an encrypted log. No sync was tried, so nothing says that the commit before it is lost.
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void Opted_out_commit_and_a_failed_write_before_the_sync_of_the_checkpoint(string password)
        {
            using var file = new SeededFile(password);
            file.Seed();
            using (var engine = new LiteEngine(file.Settings(durable: false)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var hits = 0;
                engine.SimulateCrashPoint = point =>
                {
                    if (point != "log-after-buffer-flush") return;
                    hits++;
                    throw new IOException("No space left on device");
                };
                db.GetCollection("rows").Insert(Row(1));
                hits.Should().Be(1);
                Action next = () => db.GetCollection("rows").Insert(Row(2));
                next.Should().Throw<IOException>().WithMessage("*No space left on device*");
            }
            file.VerifyRows(1);
        }

        /// <summary>A caller's log stream has no name to sync: the first flush of a checkpoint that succeeds covers the commit.</summary>
        [Theory]
        [InlineData(1, false)]
        [InlineData(2, true)]
        public void Opted_out_commit_in_a_log_stream(int failing, bool saved)
        {
            using var log = new FlushedStream();
            var settings = new EngineSettings { DataStream = new MemoryStream(), LogStream = log, DurableCommits = false, CheckpointSyncs = 4 };
            using (var seed = new LiteDatabase(new LiteEngine(settings))) seed.CheckpointSize = 1;
            using var engine = new LiteEngine(settings);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var flushes = 0;
            var checkpointing = false;
            engine.CheckpointStage = stage => checkpointing = true;
            log.Flushing = () => { if (checkpointing && ++flushes == failing) throw new IOException("flush failed"); };
            var insert = Record.Exception(() => db.GetCollection("rows").Insert(Row(1)));
            flushes.Should().Be(failing);
            if (saved) insert.Should().BeNull();
            else insert.Should().BeAssignableTo<IOException>();
        }

        private sealed class FlushedStream : MemoryStream
        {
            internal Action Flushing { get; set; }

            public override void Flush() => this.Flushing?.Invoke();
        }

        /// <summary>Thread.Interrupt ends the checkpoint, not the saved commit; the thread still gets its interrupt.</summary>
        [Fact]
        public void Interrupt_during_the_checkpoint_is_handed_back()
        {
            using var file = new SeededFile(null);
            file.Seed();
            using (var engine = new LiteEngine(file.Settings(durable: true)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                engine.CheckpointStage = stage =>
                {
                    if (stage != "before-index-lock") return;
                    Thread.CurrentThread.Interrupt();
                    Thread.Sleep(Bound);
                };
                OnThread(() =>
                {
                    db.GetCollection("rows").Insert(Row(1));
                    Action sleep = () => Thread.Sleep(1);
                    sleep.Should().Throw<ThreadInterruptedException>();
                });
            }
            file.VerifyRows(1);
        }

        /// <summary>
        /// The open of an older file rebuilds its indexes in a commit with a checkpoint of its own. When that
        /// checkpoint fails, the engine is stopped: the open says so, and the next one finds everything.
        /// </summary>
        [Theory]
        [InlineData(ConnectionType.Direct, null)]
        [InlineData(ConnectionType.Direct, "secret")]
        [InlineData(ConnectionType.Shared, null)]
        [InlineData(ConnectionType.Shared, "secret")]
        public void Open_reports_the_failed_checkpoint_of_an_index_migration(ConnectionType connection, string password)
        {
            const int count = 2000;
            using var file = new SeededFile(password);
            using (var db = file.Open(ConnectionType.Direct))
            {
                var rows = db.GetCollection("rows");
                rows.Insert(Enumerable.Range(1, count).Select(id => new BsonDocument { ["_id"] = id, ["key"] = count - id }));
                rows.EnsureIndex("computed", "$.key + 0");
                db.CheckpointSize = 1;
            }
            IndexMigration_Tests.RewriteHeaders(file.Filename, password, header =>
            {
                header[HeaderPage.P_FILE_VERSION] = 9;
                header[EnginePragmas.P_INDEX_ORDER_VERSION] = 0;
                Array.Clear(header, EnginePragmas.P_COLLATION_STAMP, 4);
            });

            var hits = 0;
            // Conversions sync the data file before; the migration is what fills the log.
            using (new SyncErrno(path =>
                path == file.Filename && File.Exists(file.Log) && new FileInfo(file.Log).Length > 100_000 && ++hits > 0 ? EIO : 0))
            {
                // A Shared connection opens the storage with its first call. (With one file, that call leaves the
                // checkpoint to the idle writer.)
                using var db = connection == ConnectionType.Shared ? file.Open(connection, oneFile: false) : null;
                Action open = () =>
                {
                    if (db != null) db.GetCollection("rows").Count();
                    else file.Open(connection).Dispose();
                };
                open.Should().Throw<IOException>();
                hits.Should().BeGreaterThan(0);
            }
            for (var pass = 0; pass < 2; pass++)
            {
                using var db = file.Open(connection);
                var rows = db.GetCollection("rows");
                rows.FindAll().Select(x => x["_id"].AsInt32).Should().Equal(Enumerable.Range(1, count));
                rows.Find("$.key + 0 = 7").Single()["_id"].AsInt32.Should().Be(count - 7);
                db.Checkpoint();
            }
        }

        public static IEnumerable<object[]> Failures()
        {
            yield return new object[] { null, false };
            yield return new object[] { new IOException("full"), false };
            yield return new object[] { new LiteException(LiteException.LOCK_TIMEOUT, "busy"), false };
            yield return new object[] { new EndOfStreamException(), true };
            yield return new object[] { new LiteException(LiteException.CHECKSUM_MISMATCH, "page"), true };
            yield return new object[] { new LiteException(LiteException.INVALID_DATAFILE_STATE, "page"), true };
            yield return new object[] { new IOException("closed", new IOException("cause", new EndOfStreamException())), true };
        }

        [Theory]
        [MemberData(nameof(Failures), DisableDiscoveryEnumeration = true)]
        public void Only_wrong_content_shows_damage(Exception failure, bool damage) =>
            EngineState.ShowsDamage(failure).Should().Be(damage);

        /// <summary>Once, on another thread, after this thread's next commit and before its checkpoint.</summary>
        private static IDisposable AfterCommit(Action action)
        {
            var thread = Thread.CurrentThread;
            TransactionService.AfterCommitStateSet = transaction =>
            {
                if (Thread.CurrentThread != thread) return;
                TransactionService.AfterCommitStateSet = null;
                OnThread(action);
            };
            return new Reset();
        }

        private sealed class Reset : IDisposable
        {
            public void Dispose() => TransactionService.AfterCommitStateSet = null;
        }

        private static void OnThread(Action action)
        {
            Exception error = null;
            var thread = new Thread(() => error = Record.Exception(action)) { IsBackground = true };
            thread.Start();
            thread.Join(Bound).Should().BeTrue();
            error.Should().BeNull();
        }

        private static T Field<T>(object value, string name) =>
            (T)value.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(value);
    }
}
