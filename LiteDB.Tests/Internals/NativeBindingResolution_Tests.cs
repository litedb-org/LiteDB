using FluentAssertions;
using LiteDB.Client.Shared;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// The native binding never throws. On 32-bit ARM a C library other than glibc or musl behind
    /// <c>libc.so.6</c> (uClibc, Android bionic, the bare <c>libc</c> alias) gives an empty binding: no native
    /// admission (D-27), and callers that can do without a call, such as legacy Shared's statx mount check, see
    /// it missing. Before: the type initializer threw, and legacy Shared failed with TypeInitializationException.
    /// </summary>
    public class NativeBindingResolution_Tests
    {
        [Theory]
        [InlineData(null)]
        [InlineData("libc")]
        [InlineData("libc.so.7")]
        public void An_unbound_32_bit_arm_c_library_has_no_native_abi_and_does_not_throw(string library)
        {
            var binding = DatabaseUnixNative.ResolveArm32(library);
            binding.HasLocks.Should().BeFalse();
            binding.MountIdentity.Should().BeNull();
            binding.Stat.Should().BeNull();
            DatabaseUnixNative.ResolvesLargeFileAbi(binding).Should().BeFalse();
        }

        // macOS FAT and exFAT coordination files: the lock file is named by the path's own bytes, with no culture or
        // normalization API, so a process with invariant globalization derives the same name. Database admission there
        // uses the directory's one lock file instead (D-33).
        [Fact]
        public void The_coordination_path_lock_key_is_ordinal()
        {
            var key = DatabaseLockFile.PathKey("/Volumes/USB/Data/caf\u00e9.db-shm");
            using var sha = System.Security.Cryptography.SHA256.Create();
            var bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes("/Volumes/USB/Data/caf\u00e9.db-shm"));
            key.Should().Be("name-" + System.BitConverter.ToString(bytes, 0, 16).Replace("-", ""));
            DatabaseLockFile.PathKey("/Volumes/USB/Data/cafe\u0301.db-shm").Should().NotBe(key);
        }

        // D-33: the directory's admission lock file has one fixed name, with nothing derived from a file or a path.
        [Fact]
        public void The_folder_admission_lock_file_has_one_fixed_name()
        {
            DatabaseLockFile.Folder.Should().Be("dir");
            foreach (var name in new[] { "caf\u00e9.db", "cafe\u0301.db", "CAFE.DB", "other.db" })
            {
                var lockFile = DatabaseLockFile.Filename(System.IO.Path.Combine("Data", name), DatabaseLockFile.Folder);
                lockFile.Should().Be(System.IO.Path.Combine("Data", ".litedb-admission", "dir.lock"));
            }
        }
    }
}
