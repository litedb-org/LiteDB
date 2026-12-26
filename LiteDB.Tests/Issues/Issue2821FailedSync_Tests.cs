#if DEBUG || TESTING
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Internals;
using Xunit;
using static LiteDB.Tests.Issues.Issue2821SavedCommit_Tests;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Database files whose device sync fails: which commits are reported as saved, and which part of the log the
    /// engine writes again, so that the next successful sync covers it (see UnsyncedLogRewrite_Tests).
    /// </summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class Issue2821FailedSync_Tests
    {
        private const int EIO = 5;
        private const int EINVAL = 22;
        private const int EROFS = 30;

        /// <summary>The frames, and the start of the rest, that were completely written again.</summary>
        private sealed class Rewritten
        {
            internal readonly HashSet<long> Frames = new HashSet<long>();
            internal long Rest = long.MaxValue;

            internal Rewritten(LiteEngine engine) => Disk(engine).LogRewritten = (position, all) =>
            {
                if (all) Rest = Math.Min(Rest, position);
                else Frames.Add(position);
            };
        }

        /// <summary>
        /// An error of the device can make the system switch a file system to read-only. It then drops what it had not
        /// written, so a sync of the log or its directory that answers EROFS is a failed one, not storage that cannot sync.
        /// </summary>
        [Theory]
        [InlineData(null, ConnectionType.Direct, false)]
        [InlineData("secret", ConnectionType.Direct, false)]
        [InlineData(null, ConnectionType.Direct, true)]
        [InlineData(null, ConnectionType.Shared, false)] // two files: an engine per call
        public void Commit_on_storage_that_turned_read_only_fails(string password, ConnectionType connection, bool directory)
        {
            if (directory && Environment.OSVersion.Platform == PlatformID.Win32NT) return; // no directory syncs there
            using var file = new SeededFile(password);
            using var db = file.Open(connection, oneFile: false);
            if (!directory)
            {
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(Row(1));
            }
            try
            {
                if (directory) NativeFileSync.SimulateDirectoryErrno = path => EROFS;
                using (new SyncErrno(path => !directory && path == file.Log ? EROFS : 0))
                {
                    Action insert = () => db.GetCollection("rows").Insert(Row(2));
                    insert.Should().Throw<IOException>();
                }
            }
            finally { NativeFileSync.SimulateDirectoryErrno = null; }
        }

        /// <summary>
        /// The same when the caller opted out of syncs, and the checkpoint after the commit is the first to notice, by a
        /// write or a sync. Control: storage that cannot sync, or is full, keeps the commit in its cache.
        /// </summary>
        [Theory]
        [InlineData(EROFS, false, false)]
        [InlineData(28, false, false)] // ENOSPC of a sync: what it was to store is lost, unlike after a full disk's write
        [InlineData(EINVAL, true, true)]
        [InlineData(EINVAL, false, true)]
        [InlineData(EINVAL, true, true, true)]
        [InlineData(EINVAL, false, true, true)]
        public void Failed_checkpoint_after_a_refused_sync(int answer, bool durable, bool saved, bool data = false)
        {
            using var file = new SeededFile(null);
            file.Seed();
            using var engine = new LiteEngine(file.Settings(durable));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            if (!data) engine.SimulateDataWriteFail = page => throw CannotWrite("full");
            using (new SyncErrno(path => path == file.Log || data ? answer : 0))
            {
                var insert = Record.Exception(() => db.GetCollection("rows").Insert(Row(1)));
                if (saved) insert.Should().BeNull();
                else insert.Should().BeAssignableTo<IOException>();
            }
        }

        [Theory]
        [InlineData("read-only")]
        [InlineData("gone")]
        [InlineData("full")]
        public void Opted_out_commit_when_another_thread_cannot_write(string storage)
        {
            using var file = new SeededFile(null);
            file.Seed();
            using var engine = new LiteEngine(file.Settings(durable: false));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var writer = Thread.CurrentThread;
            TransactionService.AfterCommitStateSet = transaction =>
            {
                // Recorded, and its stop is still to come.
                if (Thread.CurrentThread == writer) Disk(engine).RecordWriteFailure("A write", CannotWrite(storage));
            };
            try
            {
                var insert = Record.Exception(() => db.GetCollection("rows").Insert(Row(1)));
                if (storage is "read-only" or "gone") insert.Should().BeAssignableTo<IOException>();
                else insert.Should().BeNull();
            }
            finally { TransactionService.AfterCommitStateSet = null; }
        }

        /// <summary>The same while the thread whose sync of the log failed has not recorded more than that yet.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)] // with a checkpoint of its own
        public void Opted_out_commit_when_another_thread_cannot_sync(int checkpointSize)
        {
            using var file = new SeededFile(null);
            file.Seed();
            using var engine = new LiteEngine(file.Settings(durable: false));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = checkpointSize;
            using var sync = new SyncErrno(path => path == file.Log ? EIO : 0);
            using var noted = new ManualResetEventSlim();
            // Time for the commit to look. Its own failure then waits for the lock that this thread holds. On a slower
            // machine it finds the recorded failure instead.
            Disk(engine).LogRewritten = (position, all) =>
            {
                if (noted.IsSet) return;
                noted.Set();
                Thread.Sleep(500);
            };
            var writer = Thread.CurrentThread;
            Exception checkpoint = null;
            var other = new Thread(() => checkpoint = Record.Exception(() => engine.Checkpoint()));
            TransactionService.AfterCommitStateSet = transaction =>
            {
                if (Thread.CurrentThread != writer) return;
                other.Start();
                noted.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            };
            try
            {
                var insert = Record.Exception(() => db.GetCollection("rows").Insert(Row(1)));
                insert.Should().BeAssignableTo<IOException>();
            }
            finally
            {
                TransactionService.AfterCommitStateSet = null;
                other.Join();
            }
            checkpoint.Should().BeAssignableTo<IOException>();
        }

        /// <summary>What .NET reports for a write on a read-only file system.</summary>
        internal static int ReadOnlyCode => Windows ? unchecked((int)0x80070013) : EROFS;

        private static bool Windows => Environment.OSVersion.Platform == PlatformID.Win32NT;

        /// <summary>What .NET reports for storage in this state.</summary>
        internal static IOException CannotWrite(string storage) => new IOException("storage: " + storage, storage switch
        {
            "read-only" => ReadOnlyCode,
            "gone" => Windows ? unchecked((int)0x80070651) : EIO, // ERROR_DEVICE_REMOVED
            "handles" => Windows ? unchecked((int)0x80070004) : 24,
            "cannot sync" => Windows ? unchecked((int)0x80070032) : EINVAL,
            _ => Windows ? unchecked((int)0x80070070) : 28
        });

        [Theory]
        [InlineData("read-only")]
        [InlineData("gone")] // also its cache, and the first to notice is a read
        [InlineData("wrapped")] // a lost connection of a caller's stream
        [InlineData("denied")]
        [InlineData("cannot sync")] // as a caller's stream or Windows reports it
        [InlineData("full")]
        [InlineData("wrapped full")]
        [InlineData("handles")]
        public void Opted_out_commit_when_the_checkpoint_cannot_write(string storage)
        {
            using var file = new SeededFile(null);
            file.Seed();
            using var engine = new LiteEngine(file.Settings(durable: false));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            Exception failure = storage switch
            {
                "wrapped" => new IOException("lost", new TimeoutException()),
                "denied" => new UnauthorizedAccessException("denied"),
                "wrapped full" => new IOException("cannot write", CannotWrite("full")),
                _ => CannotWrite(storage)
            };
            engine.CheckpointStage = stage => { if (stage == "before-index-lock") throw failure; };
            var insert = Record.Exception(() => db.GetCollection("rows").Insert(Row(1)));
            if (storage is not ("full" or "wrapped full" or "handles" or "denied" or "cannot sync")) insert.Should().BeSameAs(failure);
            else insert.Should().BeNull();
        }

        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void Only_what_no_earlier_commit_synced_is_written_again(string password)
        {
            using var file = new SeededFile(password);
            using var engine = new LiteEngine(file.Settings(durable: true));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(Row(1));
            var end = Disk(engine).GetFileLength(FileOrigin.Log);
            var rewritten = new Rewritten(engine);
            var length = 0L;
            using (new SyncErrno(path =>
            {
                if (path != file.Log) return 0;
                length = Disk(engine).GetFileLength(FileOrigin.Log);
                return EIO;
            }))
            {
                Action insert = () => db.GetCollection("rows").Insert(Row(2));
                insert.Should().Throw<IOException>();
            }
            length.Should().BeGreaterThan(end, "the second commit was in the log");
            rewritten.Rest.Should().Be(end);
        }

        /// <summary>Slots inside the confirmed part of the log, cleared by a checkpoint or used again by a commit.</summary>
        [Theory]
        [InlineData(null, true)]
        [InlineData("secret", true)]
        [InlineData(null, false)]
        [InlineData("secret", false)]
        public void Slots_written_since_the_last_sync_are_written_again(string password, bool reuse)
        {
            using var file = new SeededFile(password);
            using var engine = new LiteEngine(file.Settings(durable: true));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            for (var pass = 0; pass < 10; pass++) db.GetCollection("rows").Upsert(Enumerable.Range(0, 20).Select(Row));
            using var reader = engine.Query("rows", new Query());
            var failing = false;
            int cleared = 0;
            var written = new HashSet<long>();
            var rewritten = new Rewritten(engine);
            using (new SyncErrno(path => failing && path == file.Log ? EIO : 0))
            {
                if (reuse)
                {
                    engine.Checkpoint();
                    var end = Disk(engine).GetFileLength(FileOrigin.Log);
                    engine.SimulateDiskWriteFail = page => { if (page.Position < end) written.Add(page.Position); };
                    failing = true;
                    Exception other = null;
                    var thread = new Thread(() =>
                        other = Record.Exception(() => db.GetCollection("other").Insert(Enumerable.Range(0, 20).Select(Row))));
                    thread.Start();
                    thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
                    other.Should().BeAssignableTo<IOException>();
                    written.Should().NotBeEmpty("the commit used slots again");
                    rewritten.Frames.Should().Contain(written);
                }
                else
                {
                    engine.CheckpointStage = stage => { if (stage == "wal-slot-cleared") { cleared++; failing = true; } };
                    Action checkpoint = () => engine.Checkpoint();
                    checkpoint.Should().Throw<IOException>();
                    cleared.Should().BeGreaterThan(0);
                    rewritten.Frames.Should().HaveCount(cleared);
                }
            }
        }

        /// <summary>
        /// The log of a killed process holds a row that it never synced. A reader must not take the report of lost
        /// writes from the writer, which alone can write them again: it syncs nothing.
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void Readers_sync_nothing(string password)
        {
            using var file = Killed(password);
            var syncs = 0;
            using (new SyncErrno(path => { syncs++; return 0; }))
            {
                var settings = file.Settings(durable: true);
                settings.ReadOnly = true;
                using (var engine = new LiteEngine(settings))
                using (var db = new LiteDatabase(engine, disposeOnClose: false)) db.GetCollection("rows").Count().Should().Be(2);
                syncs.Should().Be(0);
#if NET8_0_OR_GREATER
                using (var db = file.Open(ConnectionType.Shared))
                using (var writer = file.Open(ConnectionType.Shared))
                {
                    writer.CheckpointSize.Should().Be(0);
                    syncs = 0;
                    db.GetCollection("rows").Count().Should().Be(2);
                    syncs.Should().Be(0);
                }
#endif
            }
            file.VerifyRows(1);
        }

        /// <summary>
        /// An open does not sync a log that it did not write. The first commit does, for the killed process too: when
        /// that fails, the whole log is written again, with the hidden page that holds its salt.
        /// </summary>
        [Fact]
        public void Failed_first_sync_of_an_encrypted_log_writes_all_of_it_again()
        {
            using var file = Killed("secret");
            var again = new List<(long Start, int Count)>();
            using (var engine = new LiteEngine(file.Settings(durable: true)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.GetCollection("rows").Count().Should().Be(2);
                DiskService.WrittenAgain = (path, start, count) => { if (path == file.Log) again.Add((start, count)); };
                try
                {
                    using var sync = new SyncErrno(path => path == file.Log ? EIO : 0);
                    Action insert = () => db.GetCollection("rows").Insert(Row(2));
                    insert.Should().Throw<IOException>();
                }
                finally { DiskService.WrittenAgain = null; }
            }
            var end = 0L;
            foreach (var (start, count) in again)
            {
                start.Should().Be(end);
                end += count;
            }
            end.Should().Be(new FileInfo(file.Log).Length);
            file.VerifyRows(1, 2);
        }

        private static SeededFile Killed(string password)
        {
            using var source = new SeededFile(password);
            using var db = source.Open(ConnectionType.Direct);
            db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(Row(0));
            db.Checkpoint();
            db.GetCollection("rows").Insert(Row(1));
            var file = new SeededFile(password);
            File.WriteAllBytes(file.Filename, TempFile.ReadAllBytesShared(source.Filename));
            File.WriteAllBytes(file.Log, TempFile.ReadAllBytesShared(source.Log));
            return file;
        }

        /// <summary>
        /// Until the first checkpoint nothing but the header is in the data file, and nothing else can restore it. An
        /// engine that did not create the file syncs it with its first sync of the log. When that fails, the commit is
        /// as much in doubt as after a failed sync of the log.
        /// </summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        // Commits do not wait for a common sync: on every system, as they never do on .NET Framework.
        [InlineData(true, true)]
        public void Commit_is_in_doubt_when_the_header_of_a_new_database_cannot_be_synced(bool durable, bool ungrouped)
        {
            using var file = new SeededFile(null);
            using (var db = file.Open(ConnectionType.Direct)) db.CheckpointSize = 1;
            var settings = file.Settings(durable);
            if (ungrouped) (settings.SharedMode, settings.SharedOneFile) = (true, false);
            using var engine = new LiteEngine(settings);
            using var other = new LiteDatabase(engine, disposeOnClose: false);
            var hits = 0;
            using (new SyncErrno(path => path == file.Filename && ++hits > 0 ? EIO : 0))
            {
                Action insert = () => other.GetCollection("rows").Insert(Row(1));
                insert.Should().Throw<IOException>();
                hits.Should().Be(1);
                Action next = () => other.GetCollection("rows").Count();
                next.Should().Throw<IOException>().WithMessage("Engine closed after an I/O failure*");
                var state = (EngineState)typeof(LiteEngine).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
                state.Failure.InnerException.Data[WriteFailure.FileDataKey].Should().Be("data");
            }
        }

        /// <summary>
        /// On Windows, two-file Shared connections keep their handles and lend them to streams that have no name. The
        /// failure must still say which file it was.
        /// </summary>
        [Fact]
        public void Failed_sync_of_a_leased_handle_names_its_file()
        {
            using var file = new SeededFile(null);
            using var handles = new SharedFileHandles();
            using var stream = handles.Open(file.Filename, FileMode.OpenOrCreate, FileAccess.ReadWrite, 8192, FileOptions.None);
            var synced = new List<string>();
            using (new SyncErrno(path => { synced.Add(path); return EIO; }))
            {
                Action sync = () => NativeFileSync.FlushToDisk(stream);
                sync.Should().Throw<IOException>().WithMessage("Device sync of '" + file.Filename + "' failed*");
            }
            synced.Should().Equal(file.Filename);
        }
    }
}
#endif
