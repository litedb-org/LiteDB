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

        // macOS FAT and exFAT: the lock file is named by the path, case-insensitively, in NFC.
        [Fact]
        public void The_path_lock_key_ignores_case_and_normalization()
        {
            var key = DatabaseLockFile.PathKey("/Volumes/USB/Data/caf\u00e9.db");
            key.Should().StartWith("name-").And.HaveLength(37);
            DatabaseLockFile.PathKey("/VOLUMES/usb/data/CAFE\u0301.DB").Should().Be(key);
            DatabaseLockFile.PathKey("/Volumes/USB/Data/other.db").Should().NotBe(key);
        }
    }
}
