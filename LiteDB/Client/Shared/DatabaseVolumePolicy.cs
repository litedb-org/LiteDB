using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// The volume is not qualified for native admission (network storage, FUSE, 9p, virtiofs,
    /// a filesystem outside the allow-list, unknown locality). Direct and legacy Shared opens
    /// continue without native admission (D-23); Shared one-file refuses.
    /// </summary>
    internal sealed class UnqualifiedStorageException : IOException
    {
        internal UnqualifiedStorageException()
            : base("Native database admission requires a qualified local filesystem; " +
                "network storage and volumes of unknown locality are not qualified.") { }
    }

    internal static class DatabaseVolumePolicy
    {
        internal static bool IsNative(SafeFileHandle handle, string filename, bool allowFallback)
        {
            var native = false;
            var local = false;
            if (DatabaseFileIdentity.Windows)
            {
                // The caller has already canonicalized this namespace and opened
                // the actual file. Inspect that handle's filesystem directly;
                // walking every parent with GetVolumePathNameW is unnecessary and
                // can observe a different mount from the admitted handle.
                var format = new StringBuilder(64);
                if (!GetVolumeInformationByHandleW(handle, null, 0, out _, out _, out _, format, format.Capacity))
                    throw DatabaseFileLock.Error("Database volume inspection");
                var drive = GetDriveTypeW(System.IO.Path.GetPathRoot(filename));
                local = drive == 2 || drive == 3 || drive == 6; // removable, fixed, RAM
                native = local && (format.ToString() == "NTFS" || format.ToString() == "ReFS");
            }
            else
            {
                var bytes = new byte[4096];
                if (DatabaseUnixNative.Api.FileSystemStat(handle, bytes) != 0) throw DatabaseFileLock.Error("fstatfs");
                if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                {
                    var type = Encoding.ASCII.GetString(bytes, 72, 16).TrimEnd('\0');
                    local = (BitConverter.ToUInt32(bytes, 64) & 0x1000) != 0; // MNT_LOCAL
                    native = local && (type == "apfs" || type == "hfs");
                }
                else
                {
                    var type = BitConverter.ToUInt32(bytes, 0);
                    native = type == 0xef53 || type == 0x58465342 || type == 0x9123683e ||
                        type == 0x01021994 || type == 0x794c7630;
                    local = native;
                    if (!native && allowFallback) local = LinuxLocalMount(handle, filename, type);
                }
            }
#if DEBUG || TESTING
            if (DatabaseFileIdentity.UnsupportedVolume?.Invoke(filename) == true) native = false;
#endif
            if (native) return true;
            if (allowFallback && local)
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                    RequireDatabaseMount(filename);
                return false;
            }
            throw new UnqualifiedStorageException();
        }

        /// <summary>
        /// Qualifies the volume of a database file that does not exist yet by its directory, which
        /// holds any file created in it. Checked before creating, so a refused create leaves no file.
        /// </summary>
        internal static void RequireNativeDirectory(string filename)
        {
            using var directory = DatabaseFileIdentity.OpenDirectory(System.IO.Path.GetDirectoryName(filename));
            IsNative(directory, filename, allowFallback: false);
        }

        private static string[] Mount(string filename)
        {
            // Inspect the current mount namespace. Unknown or inaccessible topology
            // cannot authorize a fallback. Escapes are defined by proc mountinfo.
            return File.ReadLines("/proc/self/mountinfo").Select(line => line.Split(' '))
                .Where(parts => parts.Length > 8 && (filename == Unescape(parts[4]) ||
                    filename.StartsWith(Unescape(parts[4]).TrimEnd('/') + "/", StringComparison.Ordinal)))
                .OrderByDescending(parts => Unescape(parts[4]).Length).FirstOrDefault()
                ?? throw new IOException("Cannot establish the database mount's locality.");
        }

        private static string Unescape(string value) => value.Replace("\\040", " ")
            .Replace("\\011", "\t").Replace("\\012", "\n").Replace("\\134", "\\");

        internal static void RequireDatabaseMount(string filename)
        {
            if (IsFileOnlyMount(filename))
                throw new IOException("File-only bind mounts cannot preserve the database/WAL namespace.");
        }

        /// <summary>Linux: whether <paramref name="filename"/> is itself a mount point (statx mount ID, else mountinfo).</summary>
        internal static bool IsFileOnlyMount(string filename) =>
            DatabaseMountIdentity.IsFileMount(filename) ?? (Unescape(Mount(filename)[4]) == filename);

        private static bool LinuxLocalMount(SafeFileHandle handle, string filename, uint type)
        {
            var mount = Mount(filename);
            var stat = new byte[256];
            if (DatabaseUnixNative.Stat(handle, stat) != 0) throw DatabaseFileLock.Error("fstat mount identity");
            var device = BitConverter.ToUInt64(stat, 0);
            var major = ((device >> 8) & 0xfff) | ((device >> 32) & 0xfffff000);
            var minor = (device & 0xff) | ((device >> 12) & 0xffffff00);
            if (mount[2] != major + ":" + minor)
                throw new IOException("Database mount changed during locality inspection.");
            var separator = Array.IndexOf(mount, "-");
            if (separator < 0 || separator + 2 >= mount.Length) return false;
            var format = mount[separator + 1];
            // ZFS uses virtual device numbers. Its in-kernel filesystem type is
            // local; FUSE implementations remain unqualified. Other local formats
            // need a block device represented by this kernel, not a remote denylist.
            if (format == "zfs" && type == 0x2fc12fc1) return true;
            if (format.StartsWith("fuse", StringComparison.Ordinal) || format == "9p" || format == "virtiofs") return false;
            // Positive single-host format knowledge is separate from qualification
            // of the admission primitive. A block device alone could be GFS2/OCFS2.
            var localFormats = new[] { "f2fs", "jfs", "nilfs2", "reiserfs", "vfat", "exfat", "ntfs3", "udf", "ufs", "minix", "bcachefs" };
            return localFormats.Contains(format) && major != 0 && Directory.Exists("/sys/dev/block/" + mount[2]);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, StringBuilder name, int size,
            out uint serial, out uint componentLength, out uint flags, StringBuilder format, int formatSize);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetDriveTypeW(string root);
    }
}
