using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// Classifies the volume of an opened database file (or of the directory of a file not created yet)
    /// for native admission. Every local kernel file system is <see cref="StorageClass.Native"/>: its locks
    /// reach every process of this kernel. Network, virtual and unknown storage is refused unless the
    /// connection opts in (D-23, docs/storage-support.md).
    /// </summary>
    internal static class DatabaseVolumePolicy
    {
        /// <summary>The volume's class; throws <see cref="UnqualifiedStorageException"/> unless it is native.</summary>
        internal static StorageVolume Qualify(SafeFileHandle handle, string filename)
        {
            var volume = Classify(handle, filename);
            if (volume.Class != StorageClass.Native) throw new UnqualifiedStorageException(filename, volume);
            return volume;
        }

        internal static StorageVolume Classify(SafeFileHandle handle, string filename)
        {
#if DEBUG || TESTING
            var forced = DatabaseFileIdentity.ForcedVolume?.Invoke(filename);
            if (forced != null) return forced;
#endif
            if (DatabaseFileIdentity.Windows)
            {
                // The caller has already canonicalized this namespace and opened the actual file.
                // Inspect that handle's file system directly; the drive type comes from the path root.
                var format = new StringBuilder(64);
                if (!GetVolumeInformationByHandleW(handle, null, 0, out _, out _, out _, format, format.Capacity))
                    throw DatabaseFileLock.Error("Database volume inspection");
                var unc = filename.StartsWith(@"\\", StringComparison.Ordinal);
                var root = System.IO.Path.GetPathRoot(filename);
                var drive = unc || string.IsNullOrEmpty(root) ? 4u : GetDriveTypeW(root.EndsWith(@"\") ? root : root + @"\");
                return ClassifyWindows(format.ToString(), drive);
            }
            var bytes = new byte[4096];
            if (DatabaseUnixNative.Api.FileSystemStat(handle, bytes) != 0) throw DatabaseFileLock.Error("fstatfs");
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                return ClassifyDarwin(Encoding.ASCII.GetString(bytes, 72, 16).TrimEnd('\0'),
                    (BitConverter.ToUInt32(bytes, 64) & 0x1000) != 0); // MNT_LOCAL
            var type = BitConverter.ToUInt32(bytes, 0);
            var known = ClassifyLinuxType(type);
            if (known == null) return LinuxMount(handle, filename, type);
            // A refusal names the mount's own format where it can (fuse.sshfs, fuseblk, nfs4) instead of the family.
            return known.Class == StorageClass.Native ? known : new StorageVolume(known.Class, MountFormat(filename) ?? known.FileSystem);
        }

        private static string MountFormat(string filename)
        {
            try
            {
                var mount = Mount(filename);
                var separator = Array.IndexOf(mount, "-");
                return separator >= 0 && separator + 1 < mount.Length ? mount[separator + 1] : null;
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { return null; }
        }

        /// <summary>Windows: any file system on a removable, fixed, CD-ROM or RAM drive is local.
        /// Remote drives (UNC paths, mapped drives) are network storage; anything else is unknown.</summary>
        internal static StorageVolume ClassifyWindows(string format, uint driveType)
        {
            switch (driveType)
            {
                case 2: case 3: case 5: case 6: return new StorageVolume(StorageClass.Native, format); // removable, fixed, CD-ROM, RAM
                case 4: return new StorageVolume(StorageClass.Network, format); // DRIVE_REMOTE
                default: return new StorageVolume(StorageClass.Unknown, format);
            }
        }

        /// <summary>macOS: every MNT_LOCAL volume is local, except FUSE. Without MNT_LOCAL it is network storage
        /// (smbfs, nfs, afpfs, webdav).</summary>
        internal static StorageVolume ClassifyDarwin(string type, bool local)
        {
            if (type.IndexOf("fuse", StringComparison.OrdinalIgnoreCase) >= 0) return new StorageVolume(StorageClass.Virtual, type);
            return new StorageVolume(local ? StorageClass.Native : StorageClass.Network, type);
        }

        /// <summary>Linux statfs f_type values whose class is known without the mount table; null otherwise.</summary>
        internal static StorageVolume ClassifyLinuxType(uint type)
        {
            switch (type)
            {
                case 0xef53: return new StorageVolume(StorageClass.Native, "ext4");
                case 0x58465342: return new StorageVolume(StorageClass.Native, "xfs");
                case 0x9123683e: return new StorageVolume(StorageClass.Native, "btrfs");
                case 0x01021994: return new StorageVolume(StorageClass.Native, "tmpfs");
                case 0x794c7630: return new StorageVolume(StorageClass.Native, "overlay");
                case 0x65735546: return new StorageVolume(StorageClass.Virtual, "fuse"); // also fuseblk and virtiofs
                case 0x01021997: return new StorageVolume(StorageClass.Virtual, "9p");
                case 0x786f4256: return new StorageVolume(StorageClass.Virtual, "vboxsf");
                case 0x6969: return new StorageVolume(StorageClass.Network, "nfs");
                case 0x517b: return new StorageVolume(StorageClass.Network, "smb");
                case 0xff534d42: return new StorageVolume(StorageClass.Network, "cifs");
                case 0xfe534d42: return new StorageVolume(StorageClass.Network, "smb2");
                case 0x00c36400: return new StorageVolume(StorageClass.Network, "ceph");
                case 0x5346414f: case 0x6b414653: return new StorageVolume(StorageClass.Network, "afs");
                case 0x73757245: return new StorageVolume(StorageClass.Network, "coda");
                case 0x564c: return new StorageVolume(StorageClass.Network, "ncp");
                // Cluster file systems on a shared block device: other hosts write the same device.
                case 0x01161970: return new StorageVolume(StorageClass.Network, "gfs2");
                case 0x7461636f: return new StorageVolume(StorageClass.Network, "ocfs2");
                case 0x0bd00bd0: return new StorageVolume(StorageClass.Network, "lustre");
                case 0x47504653: return new StorageVolume(StorageClass.Network, "gpfs");
                default: return null;
            }
        }

        private static readonly string[] VirtualFormats = { "9p", "virtiofs", "drvfs", "lxfs", "wslfs", "vboxsf", "vmhgfs", "prl_fs" };
        private static readonly string[] NetworkFormats =
            { "nfs", "nfs4", "cifs", "smb3", "smbfs", "ceph", "glusterfs", "afs", "coda", "ncpfs", "gfs2", "ocfs2", "lustre", "gpfs", "beegfs", "davfs" };

        /// <summary>
        /// Linux, an f_type outside the known set: classify by the mount's format. ZFS and file systems on a
        /// block device of this kernel are local; FUSE (also fuseblk) and VM shares are virtual; anything else,
        /// or a mount that cannot be inspected, is unknown.
        /// </summary>
        internal static StorageVolume ClassifyLinuxMount(string format, uint type, bool blockBacked)
        {
            if (format.StartsWith("fuse", StringComparison.Ordinal) || VirtualFormats.Contains(format))
                return new StorageVolume(StorageClass.Virtual, format);
            if (NetworkFormats.Contains(format) || format.StartsWith("nfs", StringComparison.Ordinal))
                return new StorageVolume(StorageClass.Network, format);
            // ZFS uses virtual device numbers. Its in-kernel file system is local.
            if (format == "zfs" && type == 0x2fc12fc1) return new StorageVolume(StorageClass.Native, format);
            return new StorageVolume(blockBacked ? StorageClass.Native : StorageClass.Unknown, format);
        }

        private static StorageVolume LinuxMount(SafeFileHandle handle, string filename, uint type)
        {
            string[] mount;
            try { mount = Mount(filename); }
            catch (IOException) { return new StorageVolume(StorageClass.Unknown, "0x" + type.ToString("x")); }
            catch (UnauthorizedAccessException) { return new StorageVolume(StorageClass.Unknown, "0x" + type.ToString("x")); }
            var separator = Array.IndexOf(mount, "-");
            var format = separator >= 0 && separator + 1 < mount.Length ? mount[separator + 1] : "0x" + type.ToString("x");
            var stat = new byte[256];
            if (DatabaseUnixNative.Stat(handle, stat) != 0) throw DatabaseFileLock.Error("fstat mount identity");
            var device = BitConverter.ToUInt64(stat, 0);
            var major = ((device >> 8) & 0xfff) | ((device >> 32) & 0xfffff000);
            var minor = (device & 0xff) | ((device >> 12) & 0xffffff00);
            // The mount found by path must be the file's own device; otherwise its format proves nothing.
            var sameDevice = mount[2] == major + ":" + minor;
            var blockBacked = sameDevice && major != 0 && Directory.Exists("/sys/dev/block/" + mount[2]);
            var volume = ClassifyLinuxMount(format, type, blockBacked);
            return volume.Class == StorageClass.Native && !sameDevice && format != "zfs"
                ? new StorageVolume(StorageClass.Unknown, format) : volume;
        }

        /// <summary>
        /// Classifies the volume of a database file that does not exist yet by its directory, which holds any
        /// file created in it. Checked before creating, so a refused create leaves no file.
        /// </summary>
        internal static StorageVolume QualifyDirectory(string filename)
        {
            using var directory = DatabaseFileIdentity.OpenDirectory(System.IO.Path.GetDirectoryName(filename));
            return Qualify(directory, filename);
        }

        internal static string[] Mount(string filename)
        {
            // Inspect the current mount namespace. Escapes are defined by proc mountinfo.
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

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, StringBuilder name, int size,
            out uint serial, out uint componentLength, out uint flags, StringBuilder format, int formatSize);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetDriveTypeW(string root);
    }
}
