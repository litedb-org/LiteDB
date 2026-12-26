using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// <c>.litedb-admission</c> below a database directory on Unix, which holds lock files that are never
    /// deleted: the path fence's <c>path-*.lock</c> files and, on Darwin, the identity lock files.
    /// Every account that may create a database in the directory must be able to create lock files in it,
    /// so it is created with the database directory's permission bits (owner, group and other rwx, setgid
    /// and sticky) instead of this process's umask. Under the common umask 022 a plain mkdir would make it
    /// 0755 in a 2775 group directory, and the first account to touch any database there would lock every
    /// other account out of creation, checkpoints and rebuilds of every database that has no lock file yet.
    /// For the same reason it gets the owner (from root) and the group of the database directory.
    /// On Linux a POSIX access ACL on the database directory (without a default ACL, which the kernel
    /// already inherits) is copied too: with an ACL the group bits are the mask, so copying them alone would
    /// give the owning group write access it does not have and lock the named entries out. Until the ACL is
    /// copied the directory has no group or other write, from mkdir on: a process that stops in between, a
    /// copy that fails, or a parent ACL that changed while it was read leaves the parent's bits without group
    /// and other write. That never grants write the parent does not grant; with an ACL the group bits are the
    /// mask, so the owning group can be left with read or search access its own ACL entry lacks.
    /// </summary>
    internal static class AdmissionDirectory
    {
        private const int EEXIST = 17;
        private const int EACCES = 13;
        private const int EPERM = 1;
        private const int EROFS = 30;

        private static bool Darwin => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        /// <summary>Creates the directory when missing and requires a real directory, not a symlink.</summary>
        /// <exception cref="UnauthorizedAccessException">The database directory is not writable.</exception>
        /// <exception cref="IOException">A read-only file system (HResult 30), or not a real directory.</exception>
        internal static void Ensure(string directory)
        {
            if (!Directory.Exists(directory)) Create(directory);
            if ((File.GetAttributes(directory) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("Database admission lock directory '" + directory + "' must be a real directory.");
            AwaitRights(directory);
        }

        /// <summary>
        /// As <see cref="DatabaseFileRights.AwaitRights"/>, for a directory that another account created just now and that
        /// this one may not even search yet, for example because the umask of its creator is 077.
        /// </summary>
        private static void AwaitRights(string path)
        {
            var directory = new DirectoryInfo(path);
            for (var attempt = 0; attempt < 100 && directory.Exists && DatabaseFileRights.IsNew(directory); attempt++)
            {
                if (MaySearch(path)) return;
                System.Threading.Thread.Sleep(5);
                directory.Refresh();
            }
        }

        // Asks for a name that is not there. A listing would read every entry, and needs a right that nobody needs here.
        private static bool MaySearch(string directory)
        {
            using var none = Open(Path.Combine(directory, ".none"));
            return !none.IsInvalid || Marshal.GetLastWin32Error() != EACCES; // any other failure is for the caller's next step
        }

        private static void Create(string directory)
        {
            using var parent = DatabaseFileIdentity.OpenDirectory(Path.GetDirectoryName(directory));
            var mode = Mode(parent) & 0x7ff; // 03777
            var acl = AccessAclToCopy(parent);
            // With an ACL to copy, no group or other write even before the ACL is written (see the summary).
            if (DatabaseUnixNative.Api.MakeDirectory(directory, (acl == null ? mode : mode & ~0x12) & 0x1ff) != 0)
            {
                var errno = Marshal.GetLastWin32Error();
                if (errno == EEXIST) return; // a concurrent creator; Ensure checks what it made
                if (errno == EACCES || errno == EPERM)
                    throw new UnauthorizedAccessException("Access to the path '" + directory + "' is denied.");
                throw new IOException("Creating database admission lock directory '" + directory + "' failed with errno " + errno + ".",
                    errno == EROFS ? EROFS : -1);
            }
            // mkdir applied the umask; restore the directory's bits on the new inode, never through a symlink.
            using var created = Open(directory);
            if (created.IsInvalid || (Mode(created) & 0xf000) != 0x4000) return;
            DatabaseFileRights.GiveToOwnerOf(created, parent);
            // A second account cannot give it to the owner of the database directory, so the list names that owner.
            // With a default ACL on the parent the kernel has already decided who gets what.
            DatabaseUnixNative.Api.ChangeMode(created, mode & ~0x12);
            if (ReadAttribute(parent, DefaultAcl) == null && DatabaseFileRights.NameOwnerOf(created, parent, 7, 7)) return;
            if (acl == null) { DatabaseUnixNative.Api.ChangeMode(created, mode); return; }
            // The parent's group bits are its ACL mask: first take no group or other write at all, then
            // let the copied ACL grant exactly what the parent grants.
            DatabaseUnixNative.Api.ChangeMode(created, mode & ~0x12);
            WriteAcl(created, acl);
        }

        /// <summary>
        /// Creates a missing lock file without following a symlink at its name (so LiteDB never creates a
        /// symlink's target) and without blocking on a FIFO, readable by the accounts the directory grants
        /// read access to.
        /// </summary>
        internal static void CreateLockFile(string path)
        {
            // Another account can have created the directory just now, and it has its rights only a moment later.
            var parent = new DirectoryInfo(Path.GetDirectoryName(path));
            var attempt = 0;
            var last = false;
            for (; !TryCreateLockFile(path, MayRetry); attempt++)
                if (!last) System.Threading.Thread.Sleep(5);

            // An entry in the directory shows that it has its rights by now, but not that it had them when this was refused.
            bool MayRetry()
            {
#if DEBUG || TESTING
                Refused?.Invoke(path);
#endif
                if (last) return false;
                last = attempt >= 100 || !IsNewAndEmpty(parent);
                return true;
            }
        }

#if DEBUG || TESTING
        /// <summary>Observer: this account may not create the lock file (path).</summary>
        [ThreadStatic] internal static Action<string> Refused;
#endif

        private static bool IsNewAndEmpty(DirectoryInfo directory)
        {
            directory.Refresh();
            if (!directory.Exists || !DatabaseFileRights.IsNew(directory)) return false;
            try { return !directory.EnumerateFileSystemInfos().Any(); }
            catch (UnauthorizedAccessException) { return true; }
        }

        // False: access was denied, and mayRetry.
        private static bool TryCreateLockFile(string path, Func<bool> mayRetry)
        {
            var directoryMode = 0x1ed; // 0755
            byte[] acl = null;
            using var directory = Open(Path.GetDirectoryName(path));
            if (!directory.IsInvalid)
            {
                directoryMode = Mode(directory);
                acl = ReadOnly(AccessAclToCopy(directory));
            }
            var mode = 0x180 | (directoryMode & 0x24); // 0600 plus the group and other read bits of the directory
            using var file = new SafeFileHandle((IntPtr)DatabaseUnixNative.Api.Open(path, ReadOnlyFlags | Creat, mode), true);
            if (file.IsInvalid)
            {
                var errno = Marshal.GetLastWin32Error();
                if (errno == EACCES && mayRetry()) return false;
                if (errno == EACCES || errno == EPERM) throw new UnauthorizedAccessException("Access to the path '" + path + "' is denied.");
                if (errno == (Darwin ? 62 : 40)) throw new IOException("Database admission lock file '" + path + "' must not be a symbolic link.");
                throw new IOException("Creating '" + path + "' failed with errno " + errno + ".", errno == EROFS ? EROFS : -1);
            }
            if ((Mode(file) & 0xf000) != 0x8000) throw new IOException("Database admission lock file '" + path + "' must be a regular file.");
            // Not through another name of a file: root must not give away what a hard link planted here points to.
            if (!directory.IsInvalid && Links(file) == 1)
            {
                DatabaseFileRights.GiveToOwnerOf(file, directory);
                if (ReadAttribute(directory, DefaultAcl) == null && DatabaseFileRights.NameOwnerOf(file, directory, 4, 6)) return true;
            }
            // Best effort: the umask removed bits; a foreign file keeps its own. With a directory ACL the
            // group bits are a mask, so the file starts private and the read-only copy of the ACL grants reads.
            DatabaseUnixNative.Api.ChangeMode(file, acl == null ? mode : 0x180);
            if (acl != null) WriteAcl(file, acl);
            return true;
        }

        private const string AccessAcl = "system.posix_acl_access";
        private const string DefaultAcl = "system.posix_acl_default";

        /// <summary>
        /// The directory's POSIX access ACL when a new entry below it would not inherit one: Linux, an
        /// extended access ACL (a plain mode has none) and no default ACL. Null otherwise. Empty when there
        /// may be an ACL that could not be read: nothing is copied, and the group bits may still be a mask.
        /// </summary>
        private static byte[] AccessAclToCopy(SafeFileHandle directory)
        {
            var inherited = ReadAttribute(directory, DefaultAcl);
            if (inherited == null) return ReadAttribute(directory, AccessAcl);
            return inherited.Length == 0 ? inherited : null;
        }

        /// <summary>
        /// The POSIX access ACL of an open file (Linux). Null when it only has mode bits. Empty when there may
        /// be one that could not be read, or that changed meanwhile.
        /// </summary>
        internal static byte[] ReadAccessAcl(SafeFileHandle file) => ReadAttribute(file, AccessAcl);

        private static byte[] ReadAttribute(SafeFileHandle handle, string name)
        {
            var get = DatabaseUnixNative.Api.GetAttribute;
            if (Darwin || get == null) return null;
            try
            {
                var size = (long)get(handle, name, null, UIntPtr.Zero);
                if (size < 0)
                {
                    var errno = Marshal.GetLastWin32Error();
                    return errno == 61 || errno == 95 || errno == 38 ? null : Array.Empty<byte>(); // ENODATA, EOPNOTSUPP, ENOSYS
                }
                if (size <= 4) return null; // no entries
                var value = new byte[size];
                size = (long)get(handle, name, value, (UIntPtr)value.Length);
                if (size != value.Length) return Array.Empty<byte>(); // changed meanwhile: copy nothing rather than a torn ACL
                return value;
            }
            catch (EntryPointNotFoundException) { return null; }
        }

        /// <summary>False when the ACL was not written; the conservative mode of the caller stays then.</summary>
        internal static bool WriteAcl(SafeFileHandle handle, byte[] acl)
        {
            if (acl.Length == 0) return false; // it could not be read
            try { return DatabaseUnixNative.Api.SetAttribute?.Invoke(handle, AccessAcl, acl, (UIntPtr)acl.Length, 0) == 0; }
            catch (EntryPointNotFoundException) { return false; }
        }

        /// <summary>
        /// A lock file's copy of the directory ACL (version header, then 8-byte entries: tag, permissions, id):
        /// the owner reads and writes, every other entry keeps at most its read permission.
        /// </summary>
        private static byte[] ReadOnly(byte[] acl)
        {
            if (acl == null || (acl.Length - 4) % 8 != 0) return null;
            var copy = (byte[])acl.Clone();
            for (var entry = 4; entry < copy.Length; entry += 8)
            {
                var tag = BitConverter.ToUInt16(copy, entry);
                var permissions = tag == 0x01 ? 6 : BitConverter.ToUInt16(copy, entry + 2) & 4; // ACL_USER_OBJ: rw
                copy[entry + 2] = (byte)permissions;
                copy[entry + 3] = 0;
            }
            return copy;
        }

        /// <summary>
        /// Open flags that neither follow a final symlink nor wait for a FIFO's writer:
        /// O_RDONLY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK. The type check after the open refuses a FIFO;
        /// O_NONBLOCK changes nothing for a regular file or a directory, or for flock.
        /// </summary>
        internal static int ReadOnlyFlags => Darwin ? 0x1000104 : 0x80800 | NoFollow;

        /// <summary>Open flags to create a file that is not there (O_EXCL, which never follows a link) for reading and writing.</summary>
        internal static int CreateNewFlags => 2 | ReadOnlyFlags | Creat | (Darwin ? 0x800 : 0x80);

        private static int Creat => Darwin ? 0x200 : 0x40;

        // O_NOFOLLOW is 0x20000 on x86 Linux and 0x8000 on the asm-generic ABIs (arm64, arm).
        private static int NoFollow => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ||
            RuntimeInformation.ProcessArchitecture == Architecture.Arm ? 0x8000 : 0x20000;

        private static SafeFileHandle Open(string path) =>
            new SafeFileHandle((IntPtr)DatabaseUnixNative.Api.Open(path, ReadOnlyFlags, 0), true);

        /// <summary>st_mode of an open file (type and permission bits).</summary>
        internal static int Mode(SafeFileHandle handle)
        {
            var stat = new byte[256];
            if (DatabaseUnixNative.Stat(handle, stat) != 0) throw DatabaseFileLock.Error("Admission directory fstat");
            return DatabaseUnixNative.StatMode(stat);
        }

        /// <summary>Hard links of an open file.</summary>
        internal static ulong Links(SafeFileHandle handle)
        {
            var stat = new byte[256];
            if (DatabaseUnixNative.Stat(handle, stat) != 0) throw DatabaseFileLock.Error("Admission lock file fstat");
            return DatabaseUnixNative.StatLinks(stat);
        }
    }
}
