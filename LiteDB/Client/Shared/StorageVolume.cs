using System;
using System.IO;

namespace LiteDB.Client.Shared
{
    /// <summary>The storage class of a database file's volume, which decides native admission.</summary>
    internal enum StorageClass
    {
        /// <summary>A local kernel file system: the native locks reach every process of this kernel.</summary>
        Native,
        /// <summary>NFS, SMB/CIFS, a Windows remote drive or UNC path, a macOS volume without MNT_LOCAL.</summary>
        Network,
        /// <summary>FUSE (including fuseblk), 9p, virtiofs, WSL drvfs, VM shared folders.</summary>
        Virtual,
        /// <summary>A file system that is neither known to be local nor provably backed by a local block device.</summary>
        Unknown,
    }

    /// <summary>A classified volume: its class, its file system name, and whether file IDs are stable on it.</summary>
    internal sealed class StorageVolume
    {
        internal StorageVolume(StorageClass storageClass, string fileSystem)
        {
            Class = storageClass;
            FileSystem = string.IsNullOrEmpty(fileSystem) ? "unknown" : fileSystem;
            // FAT file IDs are positions of directory entries: a rename can change them (Windows
            // BY_HANDLE_FILE_INFORMATION). Hard links do not exist there, so the path identifies the file.
            var name = FileSystem.ToLowerInvariant();
            UnstableIdentity = name == "vfat" || name == "msdos" || name == "exfat" || name == "fat" || name == "fat32";
        }

        internal StorageClass Class { get; }
        internal string FileSystem { get; }
        internal bool UnstableIdentity { get; }

        /// <summary>The class as reported in diagnostics and in <c>$database.nativeAdmissionOff</c>.</summary>
        internal string ClassName => Class == StorageClass.Network ? "network" : Class == StorageClass.Virtual ? "virtual"
            : Class == StorageClass.Unknown ? "unknown" : "local";

        public override string ToString() => ClassName + " storage (" + FileSystem + ")";
    }

    /// <summary>
    /// The database's storage cannot hold native admission: network or virtual storage, a file system of
    /// unknown locality, or local storage whose locks are not enforced. Direct and Shared opens refuse it
    /// unless the connection opts in with <c>Admission=unsafe-shared-storage</c> (D-23); Shared one-file
    /// always refuses.
    /// </summary>
    internal sealed class UnqualifiedStorageException : IOException
    {
        internal const string OptIn = "Admission=unsafe-shared-storage";

        /// <summary>Why the storage does not qualify, as a short diagnostic code.</summary>
        internal const string NetworkReason = "network", VirtualReason = "virtual", UnknownReason = "unknown",
            IgnoredLocksReason = "ignored-locks", UnsupportedLocksReason = "unsupported-locks";

        internal UnqualifiedStorageException(string path, StorageVolume volume, string reason = null)
            : base(Describe(path, volume, reason ?? ReasonOf(volume)))
        {
            Volume = volume;
            Reason = reason ?? ReasonOf(volume);
        }

        internal StorageVolume Volume { get; }
        internal string Reason { get; }

        private static string ReasonOf(StorageVolume volume) => volume.Class == StorageClass.Network ? NetworkReason
            : volume.Class == StorageClass.Virtual ? VirtualReason : UnknownReason;

        private static string Describe(string path, StorageVolume volume, string reason)
        {
            string where, why;
            switch (reason)
            {
                case NetworkReason:
                    where = "network storage";
                    why = "Locks on a network file system need not reach every client (NFS nolock or local_lock, SMB nobrl, " +
                        "lost server locks), so LiteDB cannot keep a second writer out.";
                    break;
                case VirtualReason:
                    where = "virtual storage";
                    why = "Locks on FUSE, 9p, virtiofs and VM shared folders are local to one mount or one VM: a writer using " +
                        "another view of the same files (the host, another container, the backing directory) does not see them.";
                    break;
                case IgnoredLocksReason:
                    where = "storage that does not enforce byte-range locks";
                    why = "A second, conflicting lock taken through another file description was granted, so a second writer " +
                        "would not be kept out.";
                    break;
                case UnsupportedLocksReason:
                    where = "storage without byte-range lock support";
                    why = "The file system refused the lock calls LiteDB uses to keep a second writer out.";
                    break;
                default:
                    where = "storage of unknown locality";
                    why = "LiteDB cannot establish that this file system is local, so it cannot rely on its locks to keep a " +
                        "second writer out.";
                    break;
            }
            return "The database '" + path + "' is on " + where + " (" + volume.FileSystem + "). " + why +
                " Concurrent writers could corrupt the database. Move the database to a local disk, or, if only one process " +
                "on one machine ever opens it, set " + OptIn + " in the connection string " +
                "(EngineSettings.Admission = AdmissionMode.UnsafeSharedStorage) to open it without cross-process locking, " +
                "as LiteDB 5 did. See docs/storage-support.md.";
        }
    }
}
