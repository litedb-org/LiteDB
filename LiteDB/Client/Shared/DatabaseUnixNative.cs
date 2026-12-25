using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static LiteDB.Client.Shared.DatabaseFileLock;

namespace LiteDB.Client.Shared
{
    internal static class DatabaseUnixNative
    {
        internal delegate int MakeDirectoryCall(string path, int mode);
        internal delegate int ChangeModeCall(SafeFileHandle handle, int mode);
        internal delegate int ChangeOwnerCall(SafeFileHandle handle, uint owner, uint group);
        // Linux fgetxattr/fsetxattr; Darwin's take extra position and option arguments and are not bound.
        internal delegate IntPtr GetAttributeCall(SafeFileHandle handle, string name, byte[] value, UIntPtr size);
        internal delegate int SetAttributeCall(SafeFileHandle handle, string name, byte[] value, UIntPtr size, int flags);
        internal delegate int OpenCall(string path, int flags, int mode);
        internal delegate int MountIdentityCall(int directory, string path, int flags, uint mask, out DatabaseMountIdentity.Statx data);
        internal delegate int StatCall(SafeFileHandle handle, byte[] data);
        internal delegate int LegacyStatCall(int version, SafeFileHandle handle, byte[] data);
        internal delegate IntPtr RealPathCall(string path, IntPtr result);
        internal delegate IntPtr ReadLinkCall(string path, out byte value, UIntPtr size);
        internal delegate int LinuxLockCall(SafeFileHandle handle, int command, ref LinuxFlock value);
        internal delegate int DarwinLockCall(SafeFileHandle handle, int command, ref DarwinFlock value);
        private delegate int ArmOpenCall(string path, int flags,
            long x2, long x3, long x4, long x5, long x6, long x7, int mode);
        private delegate int ArmLockCall(SafeFileHandle handle, int command,
            long x2, long x3, long x4, long x5, long x6, long x7, ref DarwinFlock value);
        internal delegate int DarwinPathCall(SafeFileHandle handle, int command, byte[] path);
        private delegate int ArmPathCall(SafeFileHandle handle, int command,
            long x2, long x3, long x4, long x5, long x6, long x7, byte[] path);

        internal sealed class Binding
        {
            internal OpenCall Open;
            internal MakeDirectoryCall MakeDirectory;
            internal ChangeModeCall ChangeMode;
            internal ChangeOwnerCall ChangeOwner;
            internal GetAttributeCall GetAttribute;
            internal SetAttributeCall SetAttribute;
            internal Func<uint> EffectiveUser;
            internal StatCall Stat, FileSystemStat;
            internal MountIdentityCall MountIdentity;
            internal LegacyStatCall LegacyStat;
            internal RealPathCall RealPath;
            internal ReadLinkCall ReadLink;
            internal Action<IntPtr> Free;
            internal LinuxLockCall LockLinux;
            internal DarwinLockCall LockDarwin;
            // Darwin only: fcntl(F_GETPATH), the path of an open file as the volume stores it now (D-33).
            internal DarwinPathCall PathDarwin;

            /// <summary>The lock calls admission needs resolved: false for a C library this code does not bind.</summary>
            internal bool HasLocks => LockLinux != null || LockDarwin != null;
        }

        private static volatile Binding _api;

        /// <summary>
        /// Resolved on first use and never throws: a C library this code does not bind gives an empty binding
        /// (<see cref="Binding.HasLocks"/> false), so the platform takes the D-27 path, and callers that can do
        /// without a call (statx mount identity) see it missing instead of a type initializer failure.
        /// </summary>
        internal static Binding Api => _api ?? (_api = Resolve());
        private static volatile bool _legacyStat;

        internal static int Stat(SafeFileHandle handle, byte[] data)
        {
            if (_legacyStat) return LegacyStat(handle, data);
            try { return Api.Stat(handle, data); }
            catch (EntryPointNotFoundException) when (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && Api.LegacyStat != null)
            {
                // glibc before 2.33 exposes __fxstat instead of fstat. Its version
                // selects the same 64-bit layout used by DatabaseFileIdentity.
                _legacyStat = true;
                return LegacyStat(handle, data);
            }
        }

        // glibc's _STAT_VER for __fxstat: 0 on arm64 (generic kernel_stat), 1 on x86-64, and 3
        // (_STAT_VER_LINUX) for the struct stat64 that __fxstat64 fills on 32-bit ARM.
        private static int LegacyStat(SafeFileHandle handle, byte[] data) =>
            Api.LegacyStat(Arm64 ? 0 : Arm32 ? 3 : 1, handle, data);

        private static bool Darwin => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
        private static bool Arm64 => RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        private static bool Arm32 => RuntimeInformation.ProcessArchitecture == Architecture.Arm;

        // Fields of the buffer Stat fills, per supported ABI:
        // - Darwin struct stat (64-bit inode): st_dev u32 0, st_mode u16 4, st_nlink u16 6, st_ino u64 8, st_uid 16, st_gid 20, st_ctimespec 64.
        // - Linux x86-64 (arch/x86/include/uapi/asm/stat.h): st_dev 0, st_ino 8, st_nlink u64 16, st_mode u32 24, st_ctime 104.
        // - Linux arm64 (include/uapi/asm-generic/stat.h): st_dev 0, st_ino 8, st_mode u32 16, st_nlink u32 20, st_ctime 104.
        // - Linux 32-bit ARM struct stat64 (arch/arm/include/uapi/asm/stat.h; glibc's fstat64 and musl's fstat
        //   fill the same 104 bytes): st_dev u64 0, st_mode u32 16, st_nlink u32 20, st_ctime u32 88 and
        //   st_ctime_nsec u32 92, then the full 64-bit st_ino at 96 (the one at 12 is truncated).
        internal static int StatMode(byte[] stat) => Darwin ? BitConverter.ToUInt16(stat, 4)
            : (int)BitConverter.ToUInt32(stat, Arm64 || Arm32 ? 16 : 24);

        // st_uid and st_gid (u32 each) follow st_mode and st_nlink, on x86-64 st_mode alone (st_nlink precedes it).
        internal static uint StatOwner(byte[] stat) => BitConverter.ToUInt32(stat, Darwin ? 16 : Arm64 || Arm32 ? 24 : 28);

        internal static uint StatGroup(byte[] stat) => BitConverter.ToUInt32(stat, Darwin ? 20 : Arm64 || Arm32 ? 28 : 32);

        internal static ulong StatLinks(byte[] stat) => Darwin ? BitConverter.ToUInt16(stat, 6)
            : Arm64 || Arm32 ? BitConverter.ToUInt32(stat, 20) : BitConverter.ToUInt64(stat, 16);

        internal static ulong StatDevice(byte[] stat) => Darwin ? BitConverter.ToUInt32(stat, 0) : BitConverter.ToUInt64(stat, 0);

        internal static ulong StatInode(byte[] stat) => BitConverter.ToUInt64(stat, !Darwin && Arm32 ? 96 : 8);

        internal static string StatChangeTime(byte[] stat)
        {
            if (!Darwin && Arm32) return BitConverter.ToUInt32(stat, 88).ToString("X16") + "." + BitConverter.ToUInt32(stat, 92).ToString("X16");
            var offset = Darwin ? 64 : 104;
            return BitConverter.ToInt64(stat, offset).ToString("X16") + "." + BitConverter.ToInt64(stat, offset + 8).ToString("X16");
        }

        /// <summary>
        /// 32-bit ARM Linux: true when the C library exports every large-file entry point bound for it
        /// (fcntl64 needs glibc 2.28). Called with an invalid descriptor, each fails with EBADF and touches no file.
        /// </summary>
        internal static bool ResolvesLargeFileAbi() => ResolvesLargeFileAbi(Api);

        internal static bool ResolvesLargeFileAbi(Binding binding)
        {
            if (binding.LockLinux == null || binding.FileSystemStat == null || binding.Stat == null) return false;
            var none = new SafeFileHandle((IntPtr)(-1), false);
            try
            {
                var probe = new LinuxFlock();
                binding.LockLinux(none, 36, ref probe);
                binding.FileSystemStat(none, new byte[4096]);
                Stat(none, new byte[256]);
                return true;
            }
            catch (EntryPointNotFoundException) { return false; }
        }

        private static Binding Resolve()
        {
            // Reuse the soname selected by the existing native-sync probe, rather
            // than assuming every netstandard host recognizes the libc alias.
            if (Arm32 && RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return ResolveArm32(NativeLibc.LibraryName);
            Binding binding;
            switch (NativeLibc.LibraryName)
            {
                case "libc":
                    binding = new Binding
                    {
                        Open = DatabaseUnixBindings.Generic.Open, MakeDirectory = DatabaseUnixBindings.Generic.MakeDirectory, ChangeMode = DatabaseUnixBindings.Generic.ChangeMode, ChangeOwner = DatabaseUnixBindings.Generic.ChangeOwner,
                        GetAttribute = DatabaseUnixBindings.Generic.GetAttribute, SetAttribute = DatabaseUnixBindings.Generic.SetAttribute,
                        EffectiveUser = DatabaseUnixBindings.Generic.EffectiveUser, Stat = DatabaseUnixBindings.Generic.Stat,
                        FileSystemStat = DatabaseUnixBindings.Generic.FileSystemStat,
                        MountIdentity = DatabaseUnixBindings.Generic.MountIdentity,
                        RealPath = DatabaseUnixBindings.Generic.RealPath, ReadLink = DatabaseUnixBindings.Generic.ReadLink,
                        Free = DatabaseUnixBindings.Generic.Free,
                        LegacyStat = DatabaseUnixBindings.Generic.LegacyStat, LockLinux = DatabaseUnixBindings.Generic.LockLinux,
                    };
                    if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                        ConfigureDarwin(binding, DatabaseUnixBindings.Generic.StatDarwinX64,
                            DatabaseUnixBindings.Generic.FileSystemStatDarwinX64, DatabaseUnixBindings.Generic.OpenDarwinArm64,
                            DatabaseUnixBindings.Generic.LockDarwin, DatabaseUnixBindings.Generic.LockDarwinArm64,
                            DatabaseUnixBindings.Generic.PathDarwin, DatabaseUnixBindings.Generic.PathDarwinArm64);
                    return binding;
                case "libc.so.6":
                    binding = new Binding
                    {
                        Open = DatabaseUnixBindings.Glibc.Open, MakeDirectory = DatabaseUnixBindings.Glibc.MakeDirectory, ChangeMode = DatabaseUnixBindings.Glibc.ChangeMode, ChangeOwner = DatabaseUnixBindings.Glibc.ChangeOwner,
                        GetAttribute = DatabaseUnixBindings.Glibc.GetAttribute, SetAttribute = DatabaseUnixBindings.Glibc.SetAttribute,
                        EffectiveUser = DatabaseUnixBindings.Glibc.EffectiveUser, Stat = DatabaseUnixBindings.Glibc.Stat,
                        FileSystemStat = DatabaseUnixBindings.Glibc.FileSystemStat,
                        MountIdentity = DatabaseUnixBindings.Glibc.MountIdentity,
                        RealPath = DatabaseUnixBindings.Glibc.RealPath, ReadLink = DatabaseUnixBindings.Glibc.ReadLink,
                        Free = DatabaseUnixBindings.Glibc.Free,
                        LegacyStat = DatabaseUnixBindings.Glibc.LegacyStat, LockLinux = DatabaseUnixBindings.Glibc.LockLinux,
                    };
                    return binding;
                case "/usr/lib/libSystem.B.dylib":
                    binding = new Binding
                    {
                        Open = DatabaseUnixBindings.System.Open, MakeDirectory = DatabaseUnixBindings.System.MakeDirectory, ChangeMode = DatabaseUnixBindings.System.ChangeMode, ChangeOwner = DatabaseUnixBindings.System.ChangeOwner,
                        EffectiveUser = DatabaseUnixBindings.System.EffectiveUser, Stat = DatabaseUnixBindings.System.Stat,
                        FileSystemStat = DatabaseUnixBindings.System.FileSystemStat,
                        RealPath = DatabaseUnixBindings.System.RealPath, ReadLink = DatabaseUnixBindings.System.ReadLink,
                        Free = DatabaseUnixBindings.System.Free,
                    };
                    if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                        ConfigureDarwin(binding, DatabaseUnixBindings.System.StatDarwinX64,
                            DatabaseUnixBindings.System.FileSystemStatDarwinX64, DatabaseUnixBindings.System.OpenDarwinArm64,
                            DatabaseUnixBindings.System.LockDarwin, DatabaseUnixBindings.System.LockDarwinArm64,
                            DatabaseUnixBindings.System.PathDarwin, DatabaseUnixBindings.System.PathDarwinArm64);
                    return binding;
                case "libc.musl-x86_64.so.1":
                    binding = new Binding
                    {
                        Open = DatabaseUnixBindings.MuslX64.Open, MakeDirectory = DatabaseUnixBindings.MuslX64.MakeDirectory, ChangeMode = DatabaseUnixBindings.MuslX64.ChangeMode, ChangeOwner = DatabaseUnixBindings.MuslX64.ChangeOwner,
                        GetAttribute = DatabaseUnixBindings.MuslX64.GetAttribute, SetAttribute = DatabaseUnixBindings.MuslX64.SetAttribute,
                        EffectiveUser = DatabaseUnixBindings.MuslX64.EffectiveUser, Stat = DatabaseUnixBindings.MuslX64.Stat,
                        FileSystemStat = DatabaseUnixBindings.MuslX64.FileSystemStat,
                        MountIdentity = DatabaseUnixBindings.MuslX64.MountIdentity,
                        RealPath = DatabaseUnixBindings.MuslX64.RealPath, ReadLink = DatabaseUnixBindings.MuslX64.ReadLink,
                        Free = DatabaseUnixBindings.MuslX64.Free,
                        LegacyStat = DatabaseUnixBindings.MuslX64.LegacyStat, LockLinux = DatabaseUnixBindings.MuslX64.LockLinux,
                    };
                    return binding;
                case "libc.musl-aarch64.so.1":
                    binding = new Binding
                    {
                        Open = DatabaseUnixBindings.MuslArm64.Open, MakeDirectory = DatabaseUnixBindings.MuslArm64.MakeDirectory, ChangeMode = DatabaseUnixBindings.MuslArm64.ChangeMode, ChangeOwner = DatabaseUnixBindings.MuslArm64.ChangeOwner,
                        GetAttribute = DatabaseUnixBindings.MuslArm64.GetAttribute, SetAttribute = DatabaseUnixBindings.MuslArm64.SetAttribute,
                        EffectiveUser = DatabaseUnixBindings.MuslArm64.EffectiveUser, Stat = DatabaseUnixBindings.MuslArm64.Stat,
                        FileSystemStat = DatabaseUnixBindings.MuslArm64.FileSystemStat,
                        MountIdentity = DatabaseUnixBindings.MuslArm64.MountIdentity,
                        RealPath = DatabaseUnixBindings.MuslArm64.RealPath, ReadLink = DatabaseUnixBindings.MuslArm64.ReadLink,
                        Free = DatabaseUnixBindings.MuslArm64.Free,
                        LegacyStat = DatabaseUnixBindings.MuslArm64.LegacyStat, LockLinux = DatabaseUnixBindings.MuslArm64.LockLinux,
                    };
                    return binding;
                default:
                    return new Binding(); // no supported C library: no native admission (D-27)
            }
        }

        /// <summary>
        /// 32-bit ARM Linux binds the large-file entry points: off_t, ino_t and the statfs block counts are
        /// 32-bit in glibc's plain fcntl, fstat and fstatfs, so a lock at 2^63 would be truncated and a large
        /// inode or volume fails with EOVERFLOW. glibc: fcntl64 (2.28), fstat64 (2.33; __fxstat64 before) and
        /// fstatfs64. musl, whose loader also answers to libc.so.6, always has a 64-bit off_t: its fcntl, fstat
        /// and fstatfs already use the 64-bit system calls and fill the same layouts. open adds O_LARGEFILE
        /// (0400000 in arch/arm/include/uapi/asm/fcntl.h), which glibc's 32-bit open omits, so a database over
        /// 2 GiB does not fail with EOVERFLOW under a 64-bit kernel.
        /// </summary>
        internal static Binding ResolveArm32(string library)
        {
            // The bare "libc" alias could be either C library, and glibc's plain fcntl would read the lock
            // range as 32-bit fields; uClibc or Android bionic are not bound at all: no admission rather than
            // the wrong bytes, and no exception either (legacy Shared still asks for statx).
            if (library != "libc.so.6") return new Binding();
            bool glibc;
            try { glibc = DatabaseUnixBindings.Glibc.Version() != IntPtr.Zero; }
            catch (EntryPointNotFoundException) { glibc = false; }
            var binding = new Binding
            {
                MakeDirectory = DatabaseUnixBindings.Glibc.MakeDirectory, ChangeMode = DatabaseUnixBindings.Glibc.ChangeMode, ChangeOwner = DatabaseUnixBindings.Glibc.ChangeOwner,
                GetAttribute = DatabaseUnixBindings.Glibc.GetAttribute, SetAttribute = DatabaseUnixBindings.Glibc.SetAttribute,
                EffectiveUser = DatabaseUnixBindings.Glibc.EffectiveUser, MountIdentity = DatabaseUnixBindings.Glibc.MountIdentity,
                RealPath = DatabaseUnixBindings.Glibc.RealPath, ReadLink = DatabaseUnixBindings.Glibc.ReadLink,
                Free = DatabaseUnixBindings.Glibc.Free,
                Stat = glibc ? DatabaseUnixBindings.Glibc.Stat64 : DatabaseUnixBindings.Glibc.Stat,
                LegacyStat = glibc ? DatabaseUnixBindings.Glibc.LegacyStat64 : (LegacyStatCall)null,
                FileSystemStat = glibc ? DatabaseUnixBindings.Glibc.FileSystemStat64 : DatabaseUnixBindings.Glibc.FileSystemStat,
                LockLinux = glibc ? DatabaseUnixBindings.Glibc.LockLinux64 : DatabaseUnixBindings.Glibc.LockLinux,
            };
            binding.Open = (path, flags, mode) => DatabaseUnixBindings.Glibc.Open(path, flags | 0x20000, mode);
            return binding;
        }

        private static void ConfigureDarwin(Binding binding, StatCall statX64, StatCall fileSystemStatX64,
            ArmOpenCall openArm64, DarwinLockCall lockX64, ArmLockCall lockArm64, DarwinPathCall pathX64, ArmPathCall pathArm64)
        {
            binding.GetAttribute = null; // POSIX ACL extended attributes are Linux only
            binding.SetAttribute = null;
            if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
            {
                binding.Stat = statX64;
                binding.FileSystemStat = fileSystemStatX64;
                binding.LockDarwin = lockX64;
                binding.PathDarwin = pathX64;
            }
            else
            {
                // Apple's arm64 variadic ABI puts the final argument on the stack.
                // The padding deliberately occupies the remaining argument registers.
                binding.Open = (path, flags, mode) => openArm64(path, flags, 0, 0, 0, 0, 0, 0, mode);
                binding.LockDarwin = (SafeFileHandle handle, int command, ref DarwinFlock value) =>
                    lockArm64(handle, command, 0, 0, 0, 0, 0, 0, ref value);
                binding.PathDarwin = (handle, command, path) => pathArm64(handle, command, 0, 0, 0, 0, 0, 0, path);
            }
        }
    }
}
