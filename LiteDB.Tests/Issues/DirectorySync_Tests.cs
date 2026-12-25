#if DEBUG || TESTING
using System;
using System.IO;
using System.Runtime.InteropServices;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// The directory sync binds the C library through <see cref="NativeLibc"/>, with the same
    /// soname fallback as file syncs, and classifies errno like them. Windows needs nothing.
    /// </summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class DirectorySync_Tests
    {
        [Fact]
        public void Directory_sync_uses_the_bound_c_library_and_classifies_errno()
        {
            var directory = Path.GetTempPath();
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                NativeFileSync.SyncDirectory(directory);
                return;
            }

            NativeLibc.LibraryName.Should().NotBeNull();
            var calls = 0;
            NativeFileSync.SimulateInterrupt = path => { calls++; return false; };
            try { NativeFileSync.SyncDirectory(directory); }
            finally { NativeFileSync.SimulateInterrupt = null; }
            calls.Should().BeGreaterThanOrEqualTo(2, "the directory is opened and then synced");

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                // procfs opens its directories and has no fsync: the answer of the sync itself is reported.
                Action unsupported = () => NativeFileSync.SyncDirectory("/proc");
                unsupported.Should().Throw<FileSyncException>().Which.IsUnsupported.Should().BeTrue();
            }

            Action missing = () => NativeFileSync.SyncDirectory(Path.Combine(directory, "litedb-missing-" + Guid.NewGuid().ToString("N")));
            missing.Should().Throw<FileSyncException>().Which.IsUnsupported.Should().BeFalse("ENOENT is a failure, not storage that cannot sync");
        }

        [Fact]
        public void A_directory_sync_closes_its_descriptor()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;
            int Open() => Directory.GetFileSystemEntries("/proc/self/fd").Length;
            var before = Open();
            for (var i = 0; i < 300; i++) NativeFileSync.SyncDirectory(Path.GetTempPath());
            Open().Should().BeLessThan(before + 150, "a leak keeps all 300");
        }

        [Fact]
        public void Without_a_c_library_a_directory_sync_reports_storage_that_cannot_sync()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
            NativeFileSync.SimulateRuntimeSync = true;
            try
            {
                Action unavailable = () => NativeFileSync.SyncDirectory(Path.GetTempPath());
                unavailable.Should().Throw<FileSyncException>().Which.IsUnsupported.Should().BeTrue("without a C library the sync cannot run");
            }
            finally { NativeFileSync.SimulateRuntimeSync = false; }
        }
    }
}
#endif
