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
            // database of the directory in this process closes, also after the first one closed.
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

        /// <summary>
        /// Another database of the directory is already admitted in this process: share its description. A writer
        /// converts the directory's admission to exclusive (atomically; refused while another process holds a
        /// database of the directory). A Shared database must be the only one of its directory in this process.
        /// Takes no lock that <see cref="Leave"/> cannot give back.
        /// </summary>
        private static void Join(Folder folder, DatabaseFileLock file, bool shared, bool candidate)
        {
            // A database of the directory renamed while open is the same file under a new name: an alias, refused as
            // two paths of one file are elsewhere (file IDs cannot tell; the volume's current name of each open file can).
            foreach (var other in Entries.Values)
                if (other.Folder == folder && other.File.CurrentPath() == file.StoredPath)
                    throw new LocalConflictException("Incompatible local Direct/Shared access or database alias.");
            // A rebuild's temporary database, next to the database it rebuilds (which this process holds for writing):
            // the directory's admission already keeps every other process out of it.
            if (candidate) return;
            if (shared || folder.Shared > 0)
                throw new LocalConflictException(FolderRule + ": this process has another database of this directory open" +
                    (shared ? "; a Shared database must be the only open database of its directory." : " in Shared mode."));
            if (!file.ReadOnly && folder.Writers == 0) folder.Lock.Lock(DatabaseFileLock.Admission, exclusive: true);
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
