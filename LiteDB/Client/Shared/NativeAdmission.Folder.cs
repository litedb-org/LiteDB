using System;
using System.Collections.Generic;
using System.IO;

namespace LiteDB.Client.Shared
{
    // D-33 (owner): on macOS FAT and exFAT (msdos, exfat) file IDs are not stable, so every database admission in
    // a directory takes the same native byte protocol on the directory's one lock file (.litedb-admission/dir.lock):
    // one writer per folder. Read-only Direct openers still coexist (D-24).
    internal sealed partial class NativeAdmission
    {
        /// <summary>The reason every refusal of a folder-keyed admission names.</summary>
        internal const string FolderRule = "macOS FAT/exFAT: one writer per folder";

        // OFD locks of two open file descriptions conflict also within one process. So this process admits every
        // database of a directory through one description of its lock file: the first admission's. Under Gate.
        private static readonly Dictionary<string, Folder> Folders = new Dictionary<string, Folder>(StringComparer.Ordinal);

        internal sealed class Folder
        {
            internal string Directory;
            // The first admission's file lock. Its description holds the directory's locks until the last
            // database of the directory in this process closes, also after the first one closed; so the first
            // database's data descriptor stays open until then too (harmless: no lock and no I/O on it).
            internal DatabaseFileLock Lock;
            internal int Writers, Readers, Shared, Candidates;
            // ReadOnlyDirect is held (D-24 marker) while a read-only Direct database is admitted here.
            internal bool ReaderMarked;
            internal int Count => Writers + Readers + Shared + Candidates;
        }

        /// <summary>The lock that holds an entry's native admission: its directory's on macOS FAT and exFAT.</summary>
        private static DatabaseFileLock LockOf(Entry entry) => entry.Folder?.Lock ?? entry.File;

        private static string FolderKey(DatabaseFileLock file) => "folder:" + file.StoredPath;

        private static Folder HeldFolder(DatabaseFileLock file) =>
            file.FolderKeyed && Folders.TryGetValue(Path.GetDirectoryName(file.StoredPath), out var folder) ? folder : null;

        private const string Alias = "Incompatible local Direct/Shared access or database alias.";

        /// <summary>
        /// One file, one host. A folder-keyed key is the path the file had when it was opened, and a database can be
        /// renamed or moved (also into another directory) while open, or deleted or replaced by another file. So every
        /// folder-keyed open compares its file with that of every folder-keyed host of this process, by current name and
        /// file ID (<see cref="DatabaseFileLock.SameDatabase"/>). The host its key found must have that file open; any
        /// other host must not.
        /// </summary>
        private static void RequireOwnPath(DatabaseFileLock file, Entry hit)
        {
            if (!file.FolderKeyed) return;
            foreach (var other in Entries.Values)
            {
                if (other.Folder == null) continue;
                var same = file.SameDatabase(other.File);
                if (other == hit ? !same : same) throw new LocalConflictException(Alias);
            }
        }

        /// <summary>
        /// Before a folder-keyed create: a host of this process whose key is this path holds a file that is no longer
        /// there (renamed, moved or deleted while open). Refused as an alias, before any file is created.
        /// </summary>
        private static void RefuseRenamedHost(string filename)
        {
            if (Entries.TryGetValue("folder:" + filename, out var stale) && stale.Folder != null)
                throw new LocalConflictException(Alias);
        }

        /// <summary>
        /// Another database of the directory is already admitted in this process: share its description. A writer
        /// converts the directory's admission to exclusive (atomically; refused while another process holds a
        /// database of the directory). A Shared database must be the only one of its directory in this process.
        /// Takes no lock that <see cref="Leave"/> cannot give back.
        /// </summary>
        private static void Join(Folder folder, DatabaseFileLock file, bool shared, bool candidate)
        {
            // A read-only fallback holds its locks on its own data file, not on the directory's lock file: nothing
            // another database could share.
            if (folder.Lock.LocksDataFile)
                throw new LocalConflictException(FolderRule + ": this process reads a database of this directory without its lock file " +
                    "(the directory is not writable); open one database of this directory at a time.");
            // The folder is found by its path. A directory that was renamed, moved or replaced since then took the held
            // lock file with it: sharing that lock would leave the directory now at this path open to other processes.
            if (!file.SameLockFile(folder.Lock))
                throw new LocalConflictException(FolderRule + ": this directory, or its lock file, was renamed, moved or replaced while " +
                    "this process had a database of it open; close that database first.");
            // A rebuild's temporary database, next to the database it rebuilds (which this process holds for writing):
            // the directory's admission already keeps every other process out of it.
            if (candidate) return;
            if (shared || folder.Shared > 0)
                throw new LocalConflictException(FolderRule + ": this process has another database of this directory open" +
                    (shared ? "; a Shared database must be the only open database of its directory." : " in Shared mode."));
            if (!file.ReadOnly && folder.Writers == 0)
            {
                try { folder.Lock.Lock(DatabaseFileLock.Admission, exclusive: true); }
                catch (IOException error) when (!(error is AdmissionConflictException) && error.Data[SharedLockFile.ErrnoKey] is int code && code == 9)
                {
                    // EBADF: the directory's lock file could only be opened for reading (DatabaseFileLock.OpenLockFile).
                    throw new LocalConflictException(FolderRule + ": this process holds this directory's lock file read-only " +
                        "(it cannot be opened for writing here), so it cannot also write a database of this directory.");
                }
            }
            if (file.ReadOnly && !folder.ReaderMarked)
            {
                folder.Lock.Lock(DatabaseFileLock.ReadOnlyDirect, exclusive: false);
                folder.ReaderMarked = true;
            }
        }

        private static void Enter(Entry entry)
        {
            var file = entry.File;
            var directory = Path.GetDirectoryName(file.StoredPath);
            if (!Folders.TryGetValue(directory, out var folder))
            {
                folder = new Folder { Directory = directory, Lock = file, ReaderMarked = file.ReadOnly && !entry.Shared };
                Folders.Add(directory, folder);
            }
            entry.Folder = folder;
            Tally(folder, entry, 1);
        }

        private static void Tally(Folder folder, Entry entry, int delta)
        {
            if (entry.Candidate) folder.Candidates += delta;
            else if (entry.Shared) folder.Shared += delta;
            else if (entry.File.ReadOnly) folder.Readers += delta;
            else folder.Writers += delta;
        }

        /// <summary>Releases an entry's native admission: its file lock, or its share of the directory's.</summary>
        private static void Release(Entry entry)
        {
            var folder = entry.Folder;
            if (folder == null)
            {
                entry.File?.Dispose();
                return;
            }
            entry.Folder = null;
            Tally(folder, entry, -1);
            try
            {
                if (folder.Count == 0)
                {
                    Folders.Remove(folder.Directory);
                    folder.Lock.Dispose();
                }
                else if (entry.Candidate) { }
                else if (!entry.Shared && !entry.File.ReadOnly && folder.Writers == 0)
                {
                    // Only read-only Direct databases remain: no other process could be admitted while this
                    // one held the directory exclusively.
                    folder.Lock.Downgrade(DatabaseFileLock.Admission);
                }
                else if (entry.File.ReadOnly && folder.Readers == 0 && folder.ReaderMarked)
                {
                    folder.Lock.Unlock(DatabaseFileLock.ReadOnlyDirect);
                    folder.ReaderMarked = false;
                }
            }
            finally
            {
                if (entry.File != folder.Lock) entry.File.Dispose();
            }
        }
    }
}
