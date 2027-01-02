using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LiteDB.Client.Shared
{
    internal static class DatabaseFileIdentity
    {
        internal static bool Windows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        private static bool Darwin => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        internal static SafeFileHandle Open(string filename, bool readOnly, bool create, bool writable = false)
        {
            if (!SupportedFor(filename)) RequirePlatform(force: true);
            SafeFileHandle handle;
            if (Windows)
            {
                // LockFileEx needs only read access. Sharing delete permits rebuild's
                // rename while the old inode remains locked until its final lease ends.
                handle = CreateFileW(WindowsPath(filename), writable ? 0xc0000000u : 0x80000000u, 7, IntPtr.Zero, create ? 4u : 3u, 0, IntPtr.Zero);
            }
            else
            {
                var flags = (readOnly ? 0 : 2) | (Darwin ? 0x1000000 : 0x80000); // O_CLOEXEC
                if (create) flags |= Darwin ? 0x200 : 0x40;
                var descriptor = DatabaseUnixNative.Api.Open(filename, flags, 0x1b6); // 0666 + umask
                handle = new SafeFileHandle((IntPtr)descriptor, true);
            }
            if (!handle.IsInvalid) return handle;
            var code = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (code == (Windows ? 3 : 2) && !Directory.Exists(System.IO.Path.GetDirectoryName(filename)))
                throw new DirectoryNotFoundException("Database directory does not exist: " + filename);
            if (code == 2) throw new FileNotFoundException("Database does not exist.", filename);
            if (code == (Windows ? 5 : 13)) throw new UnauthorizedAccessException("Database access denied: " + filename);
            if (code == (Windows ? 206 : Darwin ? 63 : 36)) throw new PathTooLongException("Database path is too long: " + filename);
            throw DatabaseFileLock.Error("Opening database admission handle");
        }

        /// <summary>A read handle on a directory, only for inspecting its volume.</summary>
        internal static SafeFileHandle OpenDirectory(string directory)
        {
            RequirePlatform();
            var handle = Windows
                ? CreateFileW(WindowsPath(directory), 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero) // FILE_FLAG_BACKUP_SEMANTICS
                : new SafeFileHandle((IntPtr)DatabaseUnixNative.Api.Open(directory, Darwin ? 0x1000000 : 0x80000, 0), true); // O_RDONLY | O_CLOEXEC
            if (!handle.IsInvalid) return handle;
            var code = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (code == (Windows ? 3 : 2) || code == 2) throw new DirectoryNotFoundException("Database directory does not exist: " + directory);
            if (code == (Windows ? 5 : 13)) throw new UnauthorizedAccessException("Database directory access denied: " + directory);
            throw DatabaseFileLock.Error("Opening database directory");
        }

        /// <summary>
        /// The identity of the file now at <paramref name="path"/>, or null when there is none. Needs no right on the
        /// file itself on Windows and Linux, and reads nothing from it. A second link, which a backup tool can make
        /// for a moment, is no other file.
        /// </summary>
        internal static string At(string path)
        {
            using var handle = Windows ? CreateFileW(WindowsPath(path), 0, 7, IntPtr.Zero, 3, 0, IntPtr.Zero)
                // O_RDONLY | O_CLOEXEC, on Linux O_PATH | O_CLOEXEC
                : new SafeFileHandle((IntPtr)DatabaseUnixNative.Api.Open(path, Darwin ? 0x1000000 : 0x280000, 0), true);
            if (!handle.IsInvalid) return Read(handle, singleLink: false);
            var code = Marshal.GetLastWin32Error();
            // Not found, or a part of the path is no directory any more.
            if (code == 2 || code == (Windows ? 3 : 20)) return null;
            if (code == (Windows ? 5 : 13)) throw new UnauthorizedAccessException("Database access denied: " + path);
            throw DatabaseFileLock.Error("Looking for the database file");
        }

        internal static string Read(SafeFileHandle handle, bool singleLink = true)
        {
            var identity = ReadIdentity(handle, singleLink);
#if DEBUG || TESTING
            return ChangedIdentity?.Invoke(identity) ?? identity;
#else
            return identity;
#endif
        }

        private static string ReadIdentity(SafeFileHandle handle, bool singleLink)
        {
            if (Windows)
            {
                if (!GetFileInformationByHandle(handle, out var info)) throw DatabaseFileLock.Error("File identity");
                if (singleLink) RequireSingleLink(info.Links);
                // ReFS uses 128-bit IDs; the legacy 64-bit file index is insufficient.
                var identity = new byte[24]; // FILE_ID_INFO: volume serial + FILE_ID_128
                if (GetFileInformationByHandleEx(handle, 18, identity, identity.Length)) return BitConverter.ToString(identity);
                // FAT and exFAT may not implement FileIdInfo: use the volume serial and the 64-bit file index.
                var code = Marshal.GetLastWin32Error();
                if (code != 1 && code != 50 && code != 87) throw DatabaseFileLock.Error("128-bit file identity");
                return info.Volume.ToString("X8") + "-" + info.IndexHigh.ToString("X8") + info.IndexLow.ToString("X8");
            }
            // Only the supported Unix ABIs reach here (DatabaseUnixNative lists their stat layouts).
            // Reserve more than sizeof(stat); never marshal an OS structure using another OS's layout.
            var bytes = new byte[256];
            var result = DatabaseUnixNative.Stat(handle, bytes);
            if (result != 0) throw DatabaseFileLock.Error("fstat");
            if (singleLink) RequireSingleLink(DatabaseUnixNative.StatLinks(bytes));
            return DatabaseUnixNative.StatDevice(bytes).ToString("X16") + "-" + DatabaseUnixNative.StatInode(bytes).ToString("X16");
        }

        /// <summary>
        /// Status-change time as an opaque value: Unix st_ctim (seconds and nanoseconds),
        /// Windows FILE_BASIC_INFO.ChangeTime. Any write, truncation, rename onto the name or
        /// metadata change moves it, including a write that restores the modification time.
        /// </summary>
        internal static string ChangeTime(SafeFileHandle handle)
        {
            if (Windows)
            {
                var basic = new byte[40]; // FILE_BASIC_INFO: creation, access, write, change, attributes
                if (!GetFileInformationByHandleEx(handle, 0, basic, basic.Length)) throw DatabaseFileLock.Error("File basic information");
                return BitConverter.ToInt64(basic, 24).ToString("X16");
            }
            var bytes = new byte[256];
            if (DatabaseUnixNative.Stat(handle, bytes) != 0) throw DatabaseFileLock.Error("fstat");
            return DatabaseUnixNative.StatChangeTime(bytes);
        }

        private static void RequireSingleLink(ulong links)
        {
            if (links != 1) throw new IOException("Database admission requires one filesystem link. " +
                "Hard-linked databases cannot safely share path-based WAL and recovery files.");
        }

        internal static string CanonicalPath(string filename)
        {
            // D-27: without the native ABI the file still opens (no admission); resolve its links in managed code.
            if (!SupportedFor(filename)) return NativeAdmission.RealPath(filename);
            filename = System.IO.Path.GetFullPath(filename);
            if (!Windows)
            {
                var pointer = DatabaseUnixNative.Api.RealPath(filename, IntPtr.Zero);
                if (pointer != IntPtr.Zero)
                {
                    try { return Marshal.PtrToStringAnsi(pointer); }
                    finally { DatabaseUnixNative.Api.Free(pointer); }
                }
                var code = Marshal.GetLastWin32Error();
                if (code == 13) throw new UnauthorizedAccessException("Database path access denied: " + filename);
                if (code == (Darwin ? 63 : 36)) throw new PathTooLongException("Database path is too long: " + filename);
                if (code == 20) throw new DirectoryNotFoundException("Database directory does not exist: " + filename);
                if (code != 2) throw DatabaseFileLock.Error("realpath");
#if DEBUG || TESTING
                PathMissing?.Invoke(filename);
#endif
                // A dangling file symlink can point into a guarded rebuild gap.
                // Treating it as a new filename would create the target while
                // consulting the alias's unrelated WAL/recovery marker names.
                if (DatabaseUnixNative.Api.ReadLink(filename, out _, (UIntPtr)1).ToInt64() >= 0)
                    throw new IOException("Cannot admit a database through an unresolved symlink: " + filename);
                var linkError = Marshal.GetLastWin32Error();
                if (linkError != 2 && linkError != 22) throw DatabaseFileLock.Error("readlink");
            }
            else
            {
                using var handle = CreateFileW(WindowsPath(filename), 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
                if (!handle.IsInvalid)
                {
                    // No name from Windows: the full path stands for it. The file identity still keys the native
                    // lock, so a second spelling (a junction into the drive) is refused as an alias.
                    return FinalPath(handle, filename) ?? filename;
                }
                var error = Marshal.GetLastWin32Error();
                if (error == 5) throw new UnauthorizedAccessException("Database path access denied: " + filename);
                if (error == 206) throw new PathTooLongException("Database path is too long: " + filename);
                if (error != 2 && error != 3) throw DatabaseFileLock.Error("Canonical database path");
#if DEBUG || TESTING
                PathMissing?.Invoke(filename);
#endif
                using var link = CreateFileW(WindowsPath(filename), 0, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                if (!link.IsInvalid)
                {
                    // Not a link: another opener created the file since the first look.
                    if (!IsReparsePoint(link)) return FinalPath(link, filename) ?? filename;
                    throw new IOException("Cannot admit a database through an unresolved reparse point: " + filename);
                }
                var linkError = Marshal.GetLastWin32Error();
                if (linkError != 2 && linkError != 3) throw DatabaseFileLock.Error("Reparse point inspection");
            }
            var parent = System.IO.Path.GetDirectoryName(filename);
            if (string.IsNullOrEmpty(parent) || parent == filename || !Directory.Exists(parent))
                throw new DirectoryNotFoundException("Database directory does not exist: " + filename);
            return System.IO.Path.Combine(CanonicalPath(parent), System.IO.Path.GetFileName(filename));
        }

        private static bool IsReparsePoint(SafeFileHandle handle)
        {
            var basic = new byte[40]; // FILE_BASIC_INFO: creation, access, write, change, attributes
            if (!GetFileInformationByHandleEx(handle, 0, basic, basic.Length)) throw DatabaseFileLock.Error("Reparse point inspection");
            return (BitConverter.ToInt32(basic, 32) & (int)FileAttributes.ReparsePoint) != 0;
        }

        /// <summary>
        /// Windows: the path of an open file or directory, without the \\?\ prefix. Null on a volume that has no such
        /// name (ERROR_INVALID_FUNCTION): RAM disk drivers such as ImDisk do not register with the mount manager.
        /// </summary>
        internal static string FinalPath(SafeFileHandle handle, string filename)
        {
#if DEBUG || TESTING
            if (NoFinalPath?.Invoke(filename) == true) return null;
#endif
            // Most paths fit in MAX_PATH. Preserve long-path support by retrying
            // with the required capacity rather than allocating 64 KiB per probe.
            var path = new StringBuilder(260);
            var size = GetFinalPathNameByHandleW(handle, path, path.Capacity, 0);
            if (size >= path.Capacity)
            {
                path.EnsureCapacity(checked((int)size + 1));
                size = GetFinalPathNameByHandleW(handle, path, path.Capacity, 0);
            }
            if (size == 0 && Marshal.GetLastWin32Error() == 1) return null;
            if (size == 0 || size >= path.Capacity) throw DatabaseFileLock.Error("Canonical database path");
            var value = path.ToString();
            return value.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)
                ? @"\\" + value.Substring(8) : value.StartsWith(@"\\?\", StringComparison.Ordinal)
                ? value.Substring(4) : value;
        }

        /// <summary>
        /// <see cref="PlatformSupported"/> for one file. Under TESTING the <c>UnsupportedPlatform</c> hook
        /// turns it off for that path, so a test takes every route a platform without the ABI takes.
        /// </summary>
        internal static bool SupportedFor(string filename)
        {
            if (!PlatformSupported) return false;
#if DEBUG || TESTING
            if (UnsupportedPlatform?.Invoke(System.IO.Path.GetFullPath(filename)) == true) return false;
#endif
            return true;
        }

        private static void RequirePlatform(bool force = false)
        {
            if (force || !PlatformSupported)
                throw new PlatformNotSupportedException("Database admission requires Windows, or 64-bit Linux/macOS with OFD locks.");
        }

        /// <summary>
        /// Windows, Linux/macOS on x64/ARM64, or Linux on 32-bit ARM whose C library exports the large-file
        /// entry points: the only targets whose native lock and stat ABIs this code marshals. Elsewhere file
        /// databases open without native admission, with the process host and a warning (D-23, D-27).
        /// </summary>
        internal static bool PlatformSupported
        {
            get
            {
                if (Windows) return true;
                var architecture = RuntimeInformation.ProcessArchitecture;
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && architecture == Architecture.Arm) return _arm32.Value;
                return (Darwin || RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) &&
                    (architecture == Architecture.X64 || architecture == Architecture.Arm64) && DatabaseUnixNative.Api.HasLocks;
            }
        }

        private static readonly Lazy<bool> _arm32 = new Lazy<bool>(DatabaseUnixNative.ResolvesLargeFileAbi);

        internal static string WindowsPath(string filename) => filename.StartsWith(@"\\?\", StringComparison.Ordinal)
            ? filename : filename.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + filename.Substring(2) : @"\\?\" + filename;

#if DEBUG || TESTING
        /// <summary>Test hook: a non-null result replaces the volume classification of that canonical path.
        /// LITEDB_TEST_STORAGE_CLASS (network, virtual or unknown) forces the class of every path.</summary>
        internal static Func<string, StorageVolume> ForcedVolume = ForcedFromEnvironment();
        /// <summary>Test hook: true treats this process as an unsupported platform for that full path.</summary>
        internal static Func<string, bool> UnsupportedPlatform;
        /// <summary>Test hook: true makes the trial lock of the enforcement probe succeed for that canonical path,
        /// as on a lock-forwarding FUSE mount.</summary>
        internal static Func<string, bool> IgnoredLocks;
        /// <summary>Test hook: true makes Windows report no path name for that path, as an ImDisk volume does.</summary>
        internal static Func<string, bool> NoFinalPath;
        /// <summary>Test hook: a non-null result replaces a file's identity, as a rename on FAT can change it.</summary>
        internal static Func<string, string> ChangedIdentity;
        /// <summary>Test observer: CanonicalPath found no file, and has not looked for a dangling link yet.</summary>
        internal static Action<string> PathMissing;

        private static Func<string, StorageVolume> ForcedFromEnvironment()
        {
            var value = Environment.GetEnvironmentVariable("LITEDB_TEST_STORAGE_CLASS");
            if (string.IsNullOrEmpty(value)) return null;
            var forced = value == "network" ? new StorageVolume(StorageClass.Network, "nfs4")
                : value == "virtual" ? new StorageVolume(StorageClass.Virtual, "fuse.test")
                : value == "unknown" ? new StorageVolume(StorageClass.Unknown, "0x0")
                : throw new InvalidOperationException("LITEDB_TEST_STORAGE_CLASS must be network, virtual or unknown.");
            return _ => forced;
        }
#endif
        [StructLayout(LayoutKind.Sequential)]
        private struct FileInformation
        {
            internal uint Attributes;
            internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
            internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string filename, uint access, uint share,
            IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, [Out] byte[] info, int size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, int size, int flags);
    }
}
