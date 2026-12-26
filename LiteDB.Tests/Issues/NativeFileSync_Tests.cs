using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    [CollectionDefinition(Name, DisableParallelization = true)]
    public class NativeFileSyncCollection
    {
        public const string Name = "NativeFileSync";

        internal static string CanonicalPath(string filename) => DatabaseFileIdentity.CanonicalPath(filename);

        internal static string LogPath(string filename) => FileHelper.GetLogFile(CanonicalPath(filename));

        internal static string DirectoryPath(string filename) => Path.GetDirectoryName(CanonicalPath(filename));
    }

    /// <summary>
    /// Released .NET runtimes lose every Unix fsync error (SystemNative_FSync returns the
    /// comparison instead of the result; dotnet/runtime#124725), so FileStream.Flush(true)
    /// succeeded after EIO. File handles are now synced natively; these tests inject the
    /// errno that native sync reports, so they run on every platform.
    /// </summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class NativeFileSync_Tests
    {
        [Theory]
        [InlineData(22, false, true)]   // EINVAL
        [InlineData(30, false, false)]  // EROFS: the system stopped writing after an error
        [InlineData(95, false, true)]   // ENOTSUP (Linux)
        [InlineData(45, true, true)]    // ENOTSUP (macOS/BSD)
        [InlineData(102, true, true)]   // EOPNOTSUPP (macOS/BSD)
        [InlineData(45, false, false)]  // EDEADLOCK on Linux, not "unsupported"
        [InlineData(5, false, false)]   // EIO
        [InlineData(28, false, false)]  // ENOSPC
        [InlineData(5, true, false)]
        public void Errno_classification_separates_unsupported_sync_from_failed_sync(int errno, bool bsd, bool unsupported)
        {
            var ex = new FileSyncException("x", errno, bsd);
            ex.IsUnsupported.Should().Be(unsupported);
            ex.HResult.Should().Be(errno);
        }

        // errno values differ between Linux and macOS/BSD (ENOTSUP is 95 vs 45); inject
        // the ones native sync reports for "cannot sync" on the running platform.
        public static TheoryData<int> UnsupportedErrnos()
        {
            var bsd = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX) ||
                System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Create("FREEBSD"));
            var data = new TheoryData<int> { 22 }; // EINVAL
            if (bsd)
            {
                data.Add(45);  // ENOTSUP
                data.Add(102); // EOPNOTSUPP
            }
            else data.Add(95); // ENOTSUP
            return data;
        }

        [Theory]
        [MemberData(nameof(UnsupportedErrnos))]
        public void Log_that_answers_cannot_sync_degrades_and_keeps_data(int errno)
        {
            using var file = new TempFile();
            using (Inject(path => IsLog(path) ? errno : 0))
            using (var db = new LiteDatabase(file.Filename))
            {
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("value");
                rows.Insert(Documents(0, 200));
                db.Checkpoint();
                rows.Update(Documents(0, 200, value: 1));
                db.Checkpoint();
                rows.Insert(Documents(200, 50, value: 1));

                DurableLogFlush(db).Should().BeFalse("storage that cannot sync must be reported, not hidden");
            }

            using var reopened = new LiteDatabase(file.Filename);
            var all = reopened.GetCollection("rows").FindAll().ToList();
            all.Should().HaveCount(250).And.OnlyContain(doc => doc["value"].AsInt32 == 1);
            reopened.GetCollection("rows").Count(Query.EQ("value", 1)).Should().Be(250);
            DurableLogFlush(reopened).Should().BeTrue();
        }

        [Fact]
        public void Failed_log_sync_stops_checkpoint_before_the_data_file_changes()
        {
            using var file = new TempFile();
            var failing = false;
            using (Inject(path => failing && IsLog(path) ? 5 : 0))
            {
                var db = new LiteDatabase(file.Filename);
                try
                {
                    db.CheckpointSize = 0;
                    var rows = db.GetCollection("rows");
                    rows.Insert(Documents(0, 100));
                    DurableLogFlush(db).Should().BeTrue();

                    var before = TempFile.ReadAllBytesShared(file.Filename);
                    failing = true;
                    Action checkpoint = () => db.Checkpoint();
                    checkpoint.Should().Throw<IOException>().Which.HResult.Should().Be(5);
                    TempFile.ReadAllBytesShared(file.Filename).Should().Equal(before, "a failed sync must stop before any data overwrite");
                    failing = false;
                }
                finally
                {
                    failing = false;
                    try { db.Dispose(); } catch (LiteException) { } catch (IOException) { }
                }
            }

            using var reopened = new LiteDatabase(file.Filename);
            reopened.GetCollection("rows").Count().Should().Be(100, "the acknowledged commits stay recoverable from the WAL");
        }

        [Fact]
        public void Failed_commit_sync_is_reported_to_the_writer()
        {
            using var file = new TempFile();
            var failing = false;
            using (Inject(path => failing && IsLog(path) ? 5 : 0))
            {
                var db = new LiteDatabase(file.Filename);
                try
                {
                    var rows = db.GetCollection("rows");
                    rows.Insert(Documents(0, 10));
                    failing = true;
                    Action insert = () => rows.Insert(Documents(10, 10));
                    insert.Should().Throw<Exception>("an unsynced commit must not be acknowledged as durable");
                }
                finally
                {
                    failing = false;
                    try { db.Dispose(); } catch (LiteException) { } catch (IOException) { }
                }
            }

            using var reopened = new LiteDatabase(file.Filename);
            reopened.GetCollection("rows").Count().Should().BeGreaterOrEqualTo(10);
        }

        // FR-AA: a native sync that keeps returning EINTR must not retry forever while the WAL
        // writer, checkpoint or close holds its locks. The budget ends in a failed sync (not
        // "cannot sync"), which the write-failure path reports and stops on.
        [UnixFact]
        public void Repeated_EINTR_on_a_file_sync_is_bounded_and_reported_as_a_failed_sync()
        {
            using var file = new TempFile();
            using var stream = new FileStream(file.Filename, FileMode.OpenOrCreate, FileAccess.ReadWrite);
            stream.WriteByte(1);
            var attempts = 0;
            NativeFileSync.SimulateInterrupt = path => path == stream.Name && ++attempts > 0;
            try
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                Action sync = () => stream.FlushToDisk();
                var failure = sync.Should().Throw<FileSyncException>().Which;
                failure.Errno.Should().Be(4, "EINTR");
                failure.IsUnsupported.Should().BeFalse("an interrupted sync failed; the storage can sync");
                attempts.Should().BeInRange(2, NativeFileSync.InterruptAttempts);
                clock.Elapsed.Should().BeLessThan(NativeFileSync.InterruptBudget + TimeSpan.FromSeconds(20));
            }
            finally { NativeFileSync.SimulateInterrupt = null; }
            stream.FlushToDisk();
        }

        [UnixFact]
        public void Repeated_EINTR_on_a_directory_open_is_bounded_and_reported_as_a_failed_sync()
        {
            var directory = Path.GetTempPath();
            var attempts = 0;
            NativeFileSync.SimulateInterrupt = path => path == directory && ++attempts > 0;
            try
            {
                Action sync = () => NativeFileSync.SyncDirectory(directory);
                var failure = sync.Should().Throw<FileSyncException>().Which;
                failure.Errno.Should().Be(4);
                failure.IsUnsupported.Should().BeFalse();
                attempts.Should().BeInRange(2, NativeFileSync.InterruptAttempts);
            }
            finally { NativeFileSync.SimulateInterrupt = null; }
            NativeFileSync.SyncDirectory(directory);
        }

        [UnixFact]
        public void Repeated_EINTR_on_a_commit_sync_fails_the_commit_and_keeps_acknowledged_data()
        {
            using var file = new TempFile();
            var failing = false;
            NativeFileSync.SimulateInterrupt = path => failing && IsLog(path);
            try
            {
                var db = new LiteDatabase(file.Filename);
                try
                {
                    var rows = db.GetCollection("rows");
                    rows.Insert(Documents(0, 10));
                    failing = true;
                    Action insert = () => rows.Insert(Documents(10, 10));
                    var failure = insert.Should().Throw<Exception>("an unsynced commit must not be acknowledged as durable").Which;
                    Chain(failure).OfType<FileSyncException>().Should().Contain(error => error.Errno == 4);
                }
                finally
                {
                    failing = false;
                    try { db.Dispose(); } catch (LiteException) { } catch (IOException) { }
                }
            }
            finally { NativeFileSync.SimulateInterrupt = null; }

            using var reopened = new LiteDatabase(file.Filename);
            reopened.GetCollection("rows").Count().Should().BeGreaterOrEqualTo(10);
        }

        private static System.Collections.Generic.IEnumerable<Exception> Chain(Exception error)
        {
            for (; error != null; error = error.InnerException) yield return error;
        }

        [Fact]
        public void Unix_binds_a_c_library_so_syncs_report_their_errors()
        {
            if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
            {
                NativeFileSync.UsesRuntimeSync.Should().BeFalse("Windows syncs through FlushFileBuffers, which throws");
                return;
            }

            NativeLibc.LibraryName.Should().NotBeNull("without a bound C library every fsync error would be lost");
            NativeLibc.TryGet(out var fsync, out _).Should().BeTrue();
            fsync(-1).Should().Be(-1, "an invalid descriptor must reach the real fsync");
            System.Runtime.InteropServices.Marshal.GetLastWin32Error().Should().Be(9, "EBADF");
            NativeFileSync.UsesRuntimeSync.Should().BeFalse();
        }

        [Fact]
        public void FileStream_subclass_that_overrides_flush_keeps_control_of_the_sync()
        {
            using var file = new TempFile();
            using var stream = new CountingFileStream(file.Filename);
            stream.WriteByte(1);
            stream.FlushToDisk();
            stream.DurableFlushes.Should().Be(1, "a caller's own Flush(bool) defines what a device sync means");
        }

        private sealed class CountingFileStream : FileStream
        {
            internal int DurableFlushes;

            internal CountingFileStream(string path) : base(path, FileMode.OpenOrCreate, FileAccess.ReadWrite) { }

            public override void Flush(bool flushToDisk)
            {
                if (flushToDisk) DurableFlushes++;
                base.Flush(flushToDisk);
            }
        }

        private static IDisposable Inject(Func<string, int> errno)
        {
            NativeFileSync.SimulateErrno = errno;
            return new Reset();
        }

        private sealed class Reset : IDisposable
        {
            public void Dispose() => NativeFileSync.SimulateErrno = null;
        }

        private static bool IsLog(string path) => path.EndsWith("-log.db", StringComparison.OrdinalIgnoreCase);

        private static bool DurableLogFlush(LiteDatabase db) =>
            db.GetCollection("$database").FindAll().Single()["durableLogFlush"].AsBoolean;

        private static BsonDocument[] Documents(int start, int count, int value = 0) =>
            Enumerable.Range(start, count).Select(id => new BsonDocument
            {
                ["_id"] = id, ["value"] = value, ["payload"] = new string('x', 200)
            }).ToArray();
    }
}
