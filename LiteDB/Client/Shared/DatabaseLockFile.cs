using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LiteDB.Client.Shared
{
    // Darwin has a common conflict domain for OFD byte locks and flock. Keep
    // admission away from the data inode's FileStream sharing locks. The sibling
    // name depends on physical identity, so replacement carries its lock with it.
    // On macOS FAT and exFAT, whose file IDs are not stable, every database admission in a
    // directory uses that directory's one lock file (D-33: one writer per folder).
    internal static class DatabaseLockFile
    {
        /// <summary>D-33: the name of the directory's admission lock file on macOS FAT and exFAT (<c>dir.lock</c>).
        /// Fixed: no file ID, no path, no normalization.</summary>
        internal const string Folder = "dir";

        /// <summary>
        /// The lock name of a Shared coordination file on macOS FAT or exFAT, whose file ID is not stable: its path,
        /// hashed byte for byte (no culture or normalization API). Only the one Shared database of the directory
        /// (D-33) has coordination files, and every participant names them after its one canonical path, which
        /// DatabasePathLock enforces on the directory's lock file. The prefix
        /// keeps it apart from the dev-ino names and the path fence's <c>path-*.lock</c> files in the same directory.
        /// </summary>
        internal static string PathKey(string canonicalPath)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            var hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(canonicalPath));
            return "name-" + BitConverter.ToString(hash, 0, 16).Replace("-", "");
        }

        internal static string Filename(string database, string identity) =>
            Path.Combine(Path.GetDirectoryName(database), ".litedb-admission", identity + ".lock");

        /// <param name="create">False: open an existing lock file only, and create neither it nor its
        /// directory (an exclusive requester that is not a participant, design 7.3: a live participant
        /// created both; without them there is nobody to ask).</param>
        internal static SafeFileHandle Open(string database, string identity, bool readOnly, bool create = true)
        {
            var filename = Filename(database, identity);
            var directory = Path.GetDirectoryName(filename);
            if (create)
            {
                AdmissionDirectory.Ensure(directory);
                DatabaseFileRights.Create(filename, database);
            }
            var attributes = File.GetAttributes(directory);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("Database admission lock directory must be a real directory.");
            var darwin = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
            // O_CREAT, O_CLOEXEC, O_NOFOLLOW, O_NONBLOCK; never truncate or unlink.
            // Unlinking even after unlock would let a racing opener lock an old
            // inode while a new opener creates and locks a different one.
            var flags = (readOnly ? 0 : 2) | (darwin ? 0x1000304 : LinuxOpenFlags());
            if (!create) flags &= ~(darwin ? 0x200 : 0x40); // without O_CREAT
            var descriptor = DatabaseUnixNative.Api.Open(filename, flags, 0x1b6);
            var handle = new SafeFileHandle((IntPtr)descriptor, true);
            try
            {
                if (handle.IsInvalid)
                {
                    var code = Marshal.GetLastWin32Error();
                    var error = DatabaseFileLock.Error("Opening database admission lock file");
                    if (code == 13) error = new IOException("Access to '" + filename + "' is denied. " + DatabaseFileRights.Advice(database), error) { Data = { [SharedLockFile.ErrnoKey] = code } };
                    if (code == 13 || code == 30 || code == 1) error.Data["AdmissionPermissionFailure"] = true;
                    throw error;
                }
                var stat = new byte[256];
                if (DatabaseUnixNative.Stat(handle, stat) != 0) throw DatabaseFileLock.Error("Admission lock file fstat");
                if ((DatabaseUnixNative.StatMode(stat) & 0xf000) != 0x8000)
                    throw new IOException("Database admission lock file must be a regular file.");
                DatabaseFileIdentity.Read(handle); // Reject hard-linked lock files too.
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }

        internal static bool IsPermissionFailure(Exception error) =>
            error is UnauthorizedAccessException ||
            (error is IOException && ((error.Data["AdmissionPermissionFailure"] is bool denied && denied) ||
                (error.HResult & 0xffff) == 30 || // read-only file system: .NET, then a lock file of our own (or EPERM)
                (error.Data[SharedLockFile.ErrnoKey] is int errno && (errno == 30 || errno == 1))));

        internal static bool IsImmutable(SafeFileHandle handle)
        {
            var stat = new byte[256];
            if (DatabaseUnixNative.Stat(handle, stat) != 0) throw DatabaseFileLock.Error("Read-only admission fstat");
            // Darwin mode: no 0222 write bits. On a volume mounted read-only the bits do not matter.
            return (BitConverter.ToUInt16(stat, 4) & 0x92) == 0 || DatabaseVolumePolicy.DarwinReadOnly(handle);
        }

        private static int LinuxOpenFlags()
        {
            // Linux keeps O_CLOEXEC and O_NONBLOCK stable, but O_NOFOLLOW is
            // 0x20000 on x86 and 0x8000 on the asm-generic ABIs (arm64/arm).
            // Using the x86 value on arm silently follows a lock-file symlink.
            switch (RuntimeInformation.ProcessArchitecture)
            {
                case Architecture.X64:
                case Architecture.X86:
                    return 0xa0840;
                case Architecture.Arm64:
                case Architecture.Arm:
                    return 0x88840;
                default:
                    throw new PlatformNotSupportedException("Unsupported Linux process architecture for database admission.");
            }
        }
    }
}
