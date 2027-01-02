using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Internals;
using Xunit;
using static LiteDB.Tests.Engine.ComputedIndexStorageFailures;
using static LiteDB.Tests.Engine.OrderedIndexFixtures;

namespace LiteDB.Tests.Engine
{
    /// <summary>Storage that refuses the rebuild of computed indexes leaves the file usable; storage that fails is reported (#3191).</summary>
    public class ComputedIndexMigrationStorage_Tests
    {
        public static TheoryData<string, int> FullDiskCodes()
        {
            var data = new TheoryData<string, int>();
            foreach (var code in Windows ? new[] { 0x70, 0x27 } : new[] { 28, 122, 69 }) data.Add(null, code);
            data.Add(Password, Windows ? 0x70 : 28);
            return data;
        }

        [Theory]
        [MemberData(nameof(FullDiskCodes))]
        public void A_full_disk_postpones_the_rebuild(string password, int code)
        {
            using var file = Create(password, count: 40);
            using var data = Failing(file);
            using var log = new FailingStream { WriteError = code };
            using (var db = Open(data, log, password))
            {
                Verify(db, 40);
                Pending(db).Should().BeTrue();
            }
            log.Failures.Should().BeGreaterThan(0);
            log.WriteError = 0;
            using (var db = Open(data, log, password))
            {
                Verify(db, 40);
                Pending(db).Should().BeFalse();
            }
        }

        [Theory]
        [InlineData(null, "log write")]
        [InlineData(null, "log sync")]
        [InlineData(null, "data sync")]
        [InlineData(Password, "log sync")]
        [InlineData(Password, "data sync")]
        public void A_failing_device_or_sync_is_not_hidden(string password, string failure)
        {
            using var file = Create(password, count: 40);
            // The checkpoint of the rebuild's own commit syncs the data file.
            if (failure == "data sync")
                CheckpointEveryCommit(file, password);
            using var data = Failing(file);
            using var log = new FailingStream();
            // A sync that reports a full disk is still a failed sync.
            var full = Windows ? 0x70 : 28;
            if (failure == "log write") log.WriteError = Windows ? 0x45D : 5;
            else if (failure == "log sync") log.SyncError = full;
            else data.SyncError = full;

            // It is reported even when only the first sync fails.
            data.FailOnce = log.FailOnce = failure != "log write";
            Action open = () => Open(data, log, password).Dispose();
            open.Should().Throw<IOException>();
            data.SyncError = log.WriteError = log.SyncError = 0;
            using var db = Open(data, log, password);
            Verify(db, 40);
            Pending(db).Should().BeFalse();
        }

        [Fact]
        public void A_log_that_cannot_be_created_postpones_the_rebuild()
        {
            using var file = Create();
            var log = FileHelper.GetLogFile(file.Filename);
            // Refused like in a folder where the user may not create files.
            Directory.CreateDirectory(log);
            try
            {
                using var db = new LiteDatabase(file.Filename);
                Verify(db);
                Pending(db).Should().BeTrue();
            }
            finally { Directory.Delete(log); }
            using var again = new LiteDatabase(file.Filename);
            Verify(again);
            Pending(again).Should().BeFalse();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)] // the stream of a shared connection on Windows
        public void A_buffered_write_that_is_refused_is_not_taken_for_a_failed_sync(bool lease)
        {
            const string full = "/dev/full"; // Linux: accepts the open and refuses every write with ENOSPC
            if (!File.Exists(full)) return;
            using var handles = new SharedFileHandles();
            var stream = lease
                ? handles.Open(full, FileMode.Open, FileAccess.Write, 4096, FileOptions.None)
                : new FileStream(full, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 4096);
            GC.SuppressFinalize(stream);
            var handle = stream.SafeFileHandle; // asking later would flush
            stream.Write(new byte[17], 0, 17);
            var error = Record.Exception(() => stream.FlushToDisk());
            handle.Dispose();
            WriteFailure.IsDiskFull(error).Should().BeTrue();
            WriteFailure.IsSync(error).Should().BeFalse();
        }

        [Fact]
        public void Any_failed_flush_of_a_callers_stream_counts_as_a_failed_sync()
        {
            using var file = new TempFile();
            using var stream = new SyncingFile(file.Filename);
            var error = Record.Exception(() => stream.FlushToDisk());
            stream.Fails = false;
            WriteFailure.IsSync(error).Should().BeTrue();
            WriteFailure.IsSync(Record.Exception(() => new SyncingStream().FlushToDisk())).Should().BeTrue();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_failed_sync_is_not_hidden_whatever_it_throws(bool wrapped)
        {
            using var file = Create(count: 40);
            using var data = Failing(file);
            using var log = new FailingStream();
            var error = new NotSupportedException("Injected sync failure");
            log.SyncException = wrapped ? new IOException("Injected", error) : error;
            Action open = () => Open(data, log, null).Dispose();
            open.Should().Throw<IOException>();
        }

        [Fact]
        public void A_log_folder_that_fails_to_sync_is_not_hidden()
        {
            using var file = Create();
            var syncs = 0;
            NativeFileSync.SimulateDirectoryErrno = _ => syncs++ == 0 ? 28 : 0;
            try
            {
                Action open = () => new LiteEngine(new EngineSettings { Filename = file.Filename, DurableCommits = true }).Dispose();
                open.Should().Throw<IOException>();
                syncs.Should().Be(1);
            }
            finally { NativeFileSync.SimulateDirectoryErrno = null; }
        }

        [Fact]
        public void A_shared_connection_does_not_hide_a_failed_data_sync()
        {
            using var file = Create();
            CheckpointEveryCommit(file, null);
            var failed = 0;
            // .NET Framework expands a short folder name such as RUNNER~1 in the name of the stream.
            var data = Path.GetFileName(file.Filename);
            // The cached handles of a shared connection on Windows have no file name to fail.
            SharedFileHandles.SimulatePosixDelete = path => Path.GetFileName(path) == data ? false : (bool?)null;
            NativeFileSync.SimulateErrno = name => Path.GetFileName(name) == data && failed++ == 0 ? (Windows ? 19 : 30) : 0;
            try
            {
                using var shared = new SharedEngine(new EngineSettings { Filename = file.Filename, SharedOneFile = false });
                using var db = new LiteDatabase(shared, disposeOnClose: false);
                var error = Record.Exception(() => db.GetCollection("rows").Count("$.Name = 'n2'"));
                failed.Should().BeGreaterThan(0);
                error.Should().BeAssignableTo<IOException>();
            }
            finally
            {
                NativeFileSync.SimulateErrno = null;
                SharedFileHandles.SimulatePosixDelete = null;
            }
        }

#if NET8_0_OR_GREATER
        [Fact]
        public void A_shared_connection_reads_from_a_read_only_volume()
        {
            using var file = Create();
            using var shared = new SharedEngine(new EngineSettings { Filename = file.Filename, SharedOneFile = false });
            shared.CoordinationStage = stage => { if (stage == "opening") throw Error(Windows ? 19 : 30); };
            using var db = new LiteDatabase(shared, disposeOnClose: false);
            for (var i = 0; i < 3; i++) Verify(db);
            Pending(db).Should().BeTrue();
            db.Invoking(x => x.GetCollection("rows").DeleteAll()).Should().Throw<IOException>();
            Verify(db);
        }
#endif

        [Fact]
        public void A_read_only_volume_is_told_apart_from_a_failing_device()
        {
            WriteFailure.IsNotPermitted(new UnauthorizedAccessException()).Should().BeTrue();
            WriteFailure.IsNotPermitted(Error(Windows ? 19 : 30)).Should().BeTrue();
            WriteFailure.IsNotPermitted(Error(Windows ? 0x45D : 5)).Should().BeFalse();
            WriteFailure.IsNotPermitted(new InvalidOperationException()).Should().BeFalse();
        }
    }
}
