#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Runtime.InteropServices;
using FluentAssertions;
using LiteDB.Client.Shared;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// The volume policy classifies the filesystem that holds the database path
    /// (statfs of the path or its nearest existing ancestor) instead of enumerating
    /// mounts. Unqualified volumes must stay refused.
    /// </summary>
    public class SharedOneFileVolumeQualification_Tests
    {
        private static bool Unix => !RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        [MappedFact]
        public void Qualified_directory_qualifies_existing_and_not_yet_created_paths()
        {
            var root = SharedMappedDirectory.Root;
            SharedCoordinationPolicy.VolumeFailure(Path.Combine(root, "probe.db")).Should().BeNull();
            SharedCoordinationPolicy.VolumeFailure(Path.Combine(root, "missing-" + Guid.NewGuid().ToString("N"), "nested", "probe.db"))
                .Should().BeNull();
            using var file = new MappedTestFile();
            File.WriteAllBytes(file, new byte[] { 1 });
            SharedCoordinationPolicy.VolumeFailure(file).Should().BeNull();
        }

        [Fact]
        public void Unix_virtual_filesystem_paths_are_refused()
        {
            if (!Unix) return;
            // devtmpfs/tmpfs on Linux, devfs on macOS: both are RAM-backed device namespaces.
            var failure = SharedCoordinationPolicy.VolumeFailure(Path.Combine("/dev", "litedb-" + Guid.NewGuid().ToString("N"), "test.db"));
            failure.Should().NotBeNull().And.Contain("/Ram/");
        }

        [Fact]
        public void Linux_tmpfs_paths_are_refused()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || !Directory.Exists("/dev/shm")) return;
            SharedCoordinationPolicy.VolumeFailure(Path.Combine("/dev/shm", "litedb-" + Guid.NewGuid().ToString("N") + ".db"))
                .Should().NotBeNull().And.Contain("/Ram/");
        }

        [MappedFact]
        public void Symlinked_directory_is_classified_by_its_target_volume()
        {
            // The former longest-mount-name match qualified this path by its spelling
            // (a qualified parent volume) although its files live on devfs/devtmpfs.
            if (!Unix) return;
            var link = Path.Combine(SharedMappedDirectory.Root, "litedb-dev-link-" + Guid.NewGuid().ToString("N"));
            File.CreateSymbolicLink(link, "/dev");
            try
            {
                SharedCoordinationPolicy.VolumeFailure(Path.Combine(link, "litedb-missing-" + Guid.NewGuid().ToString("N") + ".db"))
                    .Should().NotBeNull().And.Contain("/Ram/");
            }
            finally { File.Delete(link); }
        }

        [Fact]
        public void Windows_unc_and_device_paths_remain_unqualified()
        {
            if (Unix) return;
            SharedCoordinationPolicy.VolumeFailure(@"\\localhost\share\litedb\test.db").Should().NotBeNull();
            SharedCoordinationPolicy.VolumeFailure(@"\\?\" + Path.Combine(Path.GetTempPath(), "test.db")).Should().NotBeNull();
        }
    }
}
#endif
