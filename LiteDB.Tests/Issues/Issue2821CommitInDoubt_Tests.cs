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
                Field<bool>(Field<DiskService>(engine, "_disk"), "_unsyncedCommits").Should().Be(unsynced);
                // The first checkpoint of an engine syncs the log and then its name: that ends the doubt, if the
                // syncs report failures at all.
                engine.Checkpoint();
                Field<bool>(Field<DiskService>(engine, "_disk"), "_unsyncedCommits").Should().Be(unverified);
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
                var hits = 0;
                Exception other = null;
                using var sync = new SyncErrno(path => path == file.Log && ++hits > 0 ? EIO : 0);
                using (AfterCommit(() => other = Record.Exception(() => db.GetCollection("other").Upsert(Enumerable.Range(0, 20).Select(Row)))))
                {
                    var row = Row(0);
                    row["text"] = new string('z', 6000);
                    Action update = () => db.GetCollection("rows").Update(row);
                    update.Should().Throw<IOException>();
                    hits.Should().Be(1);
                    other.Should().BeAssignableTo<IOException>();
                }
            }
        }

        /// <summary>A Dispose that begins during the checkpoint hides no commit that may be lost, and retries no failed sync.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Dispose_during_the_checkpoint(bool durable)
        {
            using var file = new SeededFile(null);
            file.Seed();
            using var engine = new LiteEngine(file.Settings(durable));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            using var closing = new ManualResetEventSlim();
            Field<EngineState>(engine, "_state").CloseBegun = closing.Set;
            var checkpointing = false;
            var hits = 0;
            Thread close = null;
            engine.CheckpointStage = stage => checkpointing = true;
            using (new SyncErrno(path =>
            {
                if (!checkpointing || path != file.Log) return 0;
                if (++hits > 1) return 0;
                close = new Thread(() => Record.Exception(engine.Dispose));
                close.Start();
                closing.Wait(Bound).Should().BeTrue();
                return EIO;
            }))
            {
                var insert = Record.Exception(() => db.GetCollection("rows").Insert(Row(1)));
                close.Join(Bound).Should().BeTrue();
                if (durable) insert.Should().BeNull("the commit was synced before its checkpoint");
                else insert.Should().BeAssignableTo<IOException>("no sync covered the commit before one failed");
                hits.Should().Be(1, "the close does not sync the log again after a failed sync");
            }
            file.VerifyRows(1);
        }

        /// <summary>
        /// The same for a failed write or sync of the data file. The commit is saved in the log and reported so; the
        /// close leaves the log alone instead of copying it again through the handle that failed.
        /// </summary>
        [Theory]
        [InlineData(null, "sync")]
        [InlineData("secret", "sync")]
        [InlineData("secret", "write")]
        [InlineData("secret", "write-denied")]
        public void Dispose_while_the_checkpoint_fails_in_the_data_file(string password, string failure)
        {
            using var file = new SeededFile(password);
            file.Seed();
            using var events = new CheckpointEvents(file.Filename);
            using var engine = new LiteEngine(file.Settings(durable: true));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            using var closing = new ManualResetEventSlim();
            Field<EngineState>(engine, "_state").CloseBegun = closing.Set;
            var checkpointing = false;
            var uses = 0;
            Thread close = null;
            bool Fails()
            {
                if (!checkpointing || Interlocked.Increment(ref uses) > 1) return false;
                close = new Thread(() => Record.Exception(engine.Dispose));
                close.Start();
                closing.Wait(Bound).Should().BeTrue();
                return true;
            }
            engine.CheckpointStage = stage => checkpointing = true;
            if (failure != "sync") engine.SimulateDataWriteFail = page =>
            {
                if (Fails()) throw failure == "write" ? new IOException("full") : new UnauthorizedAccessException("denied");
            };
            using (new SyncErrno(path => failure == "sync" && path == file.Filename && Fails() ? EIO : 0))
            {
                db.GetCollection("rows").Insert(Row(1));
                close.Join(Bound).Should().BeTrue();
                uses.Should().Be(1, "nothing goes through the failed handle again");
                events.Messages.Should().ContainSingle();
            }
            file.VerifyRows(1);
        }

        /// <summary>A log in memory goes with the engine, also when a Dispose closes it during the failed checkpoint.</summary>
        [Fact]
        public void Dispose_while_the_checkpoint_of_a_log_in_memory_fails()
        {
            using var data = new LimitedStream(long.MaxValue);
            using var engine = new LiteEngine(new EngineSettings { DataStream = data });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 1;
            db.GetCollection("rows").Insert(Row(1));
            using var closing = new ManualResetEventSlim();
            Field<EngineState>(engine, "_state").CloseBegun = closing.Set;
            Thread close = null;
            engine.SimulateDataWriteFail = page =>
            {
                if (close != null) return;
                close = new Thread(() => Record.Exception(engine.Dispose));
                close.Start();
                closing.Wait(Bound).Should().BeTrue();
                throw new IOException("full");
            };
            Action insert = () => db.GetCollection("rows").Insert(Row(2));
            insert.Should().Throw<IOException>();
            close.Join(Bound).Should().BeTrue();
            using var reopened = new LiteDatabase(new MemoryStream(data.ToArray()));
            reopened.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1);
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
