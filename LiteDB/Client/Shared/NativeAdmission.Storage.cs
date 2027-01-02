using System;
using System.IO;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    // Registry entries, and the unlocked entries of storage that holds no native admission (D-23).
    internal sealed partial class NativeAdmission
    {
        internal sealed class Entry
        {
            // Null for an unlocked entry: the process host shares one core, but no OS lock excludes other processes.
            internal DatabaseFileLock File;
            // D-33: the directory whose lock file holds this entry's admission (macOS FAT and exFAT).
            internal Folder Folder;
            // D-33: a rebuild's temporary database that joined its directory's admission without a lock of its own.
            internal bool Candidate;
            // The registry key: the file identity, or the canonical path where identities are unstable (macOS FAT
            // and exFAT, D-33) or unavailable (unlocked entries).
            internal string Key;
            internal string Path;
            // Between LockReplacement and the end of the installation: the file at the path may be the new one already.
            internal bool Replacing;
            // Why an unlocked entry holds no native admission ($database.nativeAdmissionOff).
            internal string OffReason;
            // The storage the opt-in opened, for the warning (ReportUnsafeStorage).
            internal UnqualifiedStorageException Storage;
            internal bool Shared, OneFile, ProtectedReads;
            // The strength of a Direct admission: true holds the locks of a read-only opener, which coexists with
            // other read-only processes (D-24), false the exclusive ones of a writer. The entry keeps it when a
            // rebuild moves the locks to another file. Always false for Shared and unlocked entries.
            internal bool ReadOnly;
            internal volatile bool Faulted;
            // The lock a failed replacement took on the new file, which may be the one at the path: held as long as
            // the entry, and given back with it, so the database can be opened again once this process closed it.
            internal DatabaseFileLock Stranded;
            internal int References;
            internal readonly SharedLocalTransactionOwner HandleAdmissions = new SharedLocalTransactionOwner();
            // The one-file coordination identity this process's authorities hold bound on File.
            internal string Coordination;
            internal long CoordinationPoint;
            // The admission file that holds CoordinationPoint. A faulted replacement can leave File
            // pointing at a new inode that never got the byte; Windows refuses to unlock it (158).
            internal DatabaseFileLock CoordinationFile;
            internal int CoordinationUsers;
        }

        /// <summary>The prefix of <see cref="EngineSettings.NativeAdmissionOff"/> when the opt-in opened the file.</summary>
        internal const string UnsafeSharedStorage = "unsafe-shared-storage";

        /// <summary>True for an entry without native admission (opt-in storage or an unsupported platform).</summary>
        internal bool Unlocked => _entry.File == null;

        internal string OffReason => _entry.OffReason;

        /// <summary>
        /// A Direct open that found this process's entry in the other strength (read-only or writable): it names the
        /// entry, so the opener can look up its host, and holds no reference. A reference would let a writer run on
        /// the shared lock of a read-only host that closes meanwhile, next to writers of other processes, and it
        /// would keep that entry alive, so the opener could never take a lock of its own strength.
        /// </summary>
        private static NativeAdmission NamedOnly(Entry entry)
        {
            var named = new NativeAdmission(null) { _named = entry };
            GC.SuppressFinalize(named);
            return named;
        }

        private Entry _named;

        /// <summary>
        /// Whether a Direct host with this read-only setting may run on this admission: it holds a reference, no
        /// failed replacement left the entry without its locks, and the entry's locks have the opener's strength.
        /// </summary>
        internal bool Admits(bool readOnly)
        {
            var entry = _entry;
            return entry != null && !entry.Faulted && !entry.Shared && (entry.File == null || entry.ReadOnly == readOnly);
        }

        // A native entry is keyed by the file's identity, also on Linux and Windows FAT/exFAT: the entry's descriptor
        // pins the inode (and its number) while it is registered. A rename can change a Linux vfat file ID, so a
        // replacement rekeys by the identity of the file now at the live path. On macOS FAT and exFAT file IDs are
        // not stable (D-33): the entry is keyed by the path the volume stores (realpath, ordinal; one process has one
        // globalization mode), which every spelling and case of the name resolves to. Unlocked entries are keyed by path.
        private static string KeyOf(DatabaseFileLock file) => file.FolderKeyed ? FolderKey(file) : file.Identity;

        private static string PathKey(string path) => "path:" + (DatabaseFileIdentity.Windows ? path.ToUpperInvariant() : path);

        /// <summary>A refused Shared create must leave nothing, also not the path fence's lock file: qualify the
        /// directory before the fence, as Direct does (<see cref="QualifyCreation"/>). The opt-in continues.</summary>
        private static void RefuseUnqualifiedCreate(EngineSettings settings, bool create, bool allowUnqualified)
        {
            if (settings.ReadOnly || !create || File.Exists(DatabaseFileIdentity.CanonicalPath(settings.Filename))) return;
            try { DatabaseVolumePolicy.QualifyDirectory(settings.Filename); }
            catch (DirectoryNotFoundException) { }
            catch (UnqualifiedStorageException ex) when (!(allowUnqualified && settings.Admission == AdmissionMode.UnsafeSharedStorage))
            {
                throw new IOException("Database admission refused: " + ex.Message + (settings.SharedOneFile ? " " + OneFileUnqualified : ""), ex);
            }
            catch (UnqualifiedStorageException) { }
        }

        // Shared one-file binds its coordination by the data file's identity, which keys every native entry except
        // a folder-keyed one (D-33). One-file Shared never runs on macOS FAT/exFAT (SharedMemoryAuthority refuses that
        // storage before it binds), so the folder loop is defence in depth: IDs there are not unique (macOS 15 exFAT
        // counts in-memory vnodes), and two Shared entries with one ID are refused, not guessed.
        private static Entry FindByIdentity(string identity, string coordination)
        {
            if (Entries.TryGetValue(identity, out var entry)) return entry;
            Entry found = null, bound = null;
            var matches = 0;
            foreach (var candidate in Entries.Values)
            {
                if (candidate.Folder == null || !candidate.Shared || candidate.File.Identity != identity) continue;
                matches++;
                found = candidate;
                if (candidate.CoordinationUsers > 0 && candidate.Coordination == coordination) bound = candidate;
            }
            if (matches > 1 && bound == null)
                throw new IOException("Database admission refused: " + FolderRule + ": two Shared databases of this process on one volume " +
                    "have the same file ID; open one of them at a time.");
            return bound ?? found;
        }

        /// <summary>
        /// The open's own lock must exclude a fresh open file description of the file: F_OFD_GETLK must report it,
        /// and a writer's trial lock must be refused (<see cref="DatabaseFileLock.TrialRefused"/>). Otherwise the
        /// storage does not enforce locks and is treated like unqualified storage.
        /// </summary>
        private static void RequireEnforced(DatabaseFileLock file, string path, bool exclusive, bool dataInodeFallback)
        {
            using var probe = new DatabaseFileLock(path, true, false, path, qualify: false, readOnlyFallback: dataInodeFallback, admission: true);
            // A folder-keyed admission has no file ID to compare (D-33): its lock file is the directory's.
            if (!file.FolderKeyed && probe.Identity != file.Identity) throw new IOException("Database file changed during admission; retry opening.");
            if (probe.OnlyReaders) return; // nobody to exclude
            bool enforced;
            try { enforced = probe.Conflicts(DatabaseFileLock.Admission) && file.TrialRefused(probe, exclusive); }
            catch (IOException error) when (DatabaseFileLock.LocksUnsupported(error))
            {
                throw new UnqualifiedStorageException(path, file.Volume, UnqualifiedStorageException.UnsupportedLocksReason);
            }
            if (!enforced) throw new UnqualifiedStorageException(path, file.Volume, UnqualifiedStorageException.IgnoredLocksReason);
        }

        /// <summary>
        /// The opt-in (Admission=unsafe-shared-storage) on storage that cannot hold native admission. Both opens get an
        /// unlocked entry: Direct facades of this process still share one host, and Direct and Shared still exclude each
        /// other in it. Shared keeps the legacy protocol.
        /// </summary>
        private static NativeAdmission OpenUnqualified(EngineSettings settings, bool shared, UnqualifiedStorageException storage)
        {
            var reason = UnsafeSharedStorage + ": " + storage.Volume + ", " + storage.Reason;
            settings.NativeAdmissionOff = reason;
            using (UninterruptedLock.Enter(Gate))
            {
                var admission = OpenUnlocked(settings, reason, shared);
                if (!settings.RebuildCandidate) admission._entry.Storage = storage;
                return admission;
            }
        }

        /// <summary>
        /// The warning of the opt-in, once per file. It runs trace and event listeners, which are the application's
        /// code and may open a database themselves: call it without a lock, never where the admission is taken.
        /// </summary>
        internal static void ReportUnsafeStorage(Entry entry)
        {
            var storage = entry.Storage;
            if (storage != null) AdmissionDiagnostics.UnsafeStorage(entry.Path, storage.Volume.ClassName, storage.Volume.FileSystem, storage.Reason);
        }

        /// <summary>An open on a platform without the native lock ABI: an unlocked entry, no native call.</summary>
        internal static NativeAdmission OpenPlatformUnlocked(EngineSettings settings, string reason, bool shared = false)
        {
            using (UninterruptedLock.Enter(Gate)) return OpenUnlocked(settings, reason, shared);
        }

        private static NativeAdmission OpenUnlocked(EngineSettings settings, string reason, bool shared)
        {
            var key = PathKey(settings.Filename);
            if (Entries.TryGetValue(key, out var entry))
            {
                if (entry.Shared != shared || entry.File != null) throw RefusedByThisProcess(new LocalConflictException(Alias));
                if (entry.Faulted) throw new IOException("Native replacement failed. Close all local connections before reopening.");
                entry.References++;
                return new NativeAdmission(entry);
            }
            entry = new Entry { Key = key, Path = settings.Filename, OffReason = reason, Shared = shared, References = 1 };
            Entries.Add(key, entry);
            return new NativeAdmission(entry);
        }

        /// <summary>
        /// A Direct open that will create the file: refuses storage that cannot hold native admission before the
        /// path fence creates anything, unless the settings opt in.
        /// </summary>
        internal static void QualifyCreation(EngineSettings settings)
        {
            try { DatabaseVolumePolicy.QualifyDirectory(settings.Filename); }
            catch (UnqualifiedStorageException) when (settings.Admission == AdmissionMode.UnsafeSharedStorage) { }
            catch (UnqualifiedStorageException ex) { throw new IOException("Database admission refused: " + ex.Message, ex); }
            catch (DirectoryNotFoundException) { }
        }

        /// <summary>
        /// A mode that holds no native admission of its own (the coordinated engine): the same storage refusal as
        /// Direct and Shared, unless the settings opt in (D-26).
        /// </summary>
        internal static void RequireStorage(EngineSettings settings)
        {
            var platform = PlatformFailure(settings.Filename);
            if (platform != null)
            {
                RequirePlatformStorage(settings, platform);
                return;
            }
            var path = DatabaseFileIdentity.CanonicalPath(settings.Filename);
            StorageVolume volume;
            if (System.IO.File.Exists(path))
            {
                using var handle = DatabaseFileIdentity.Open(path, true, false);
                volume = DatabaseVolumePolicy.Classify(handle, path);
            }
            else
            {
                using var directory = DatabaseFileIdentity.OpenDirectory(System.IO.Path.GetDirectoryName(path));
                volume = DatabaseVolumePolicy.Classify(directory, path);
            }
            if (volume.Class == StorageClass.Native) return;
            var storage = new UnqualifiedStorageException(path, volume);
            if (settings.Admission != AdmissionMode.UnsafeSharedStorage) throw new IOException("Database admission refused: " + storage.Message, storage);
            if (!settings.RebuildCandidate) AdmissionDiagnostics.UnsafeStorage(path, volume.ClassName, volume.FileSystem, storage.Reason);
        }

        /// <summary>The path fence, except on a platform without the native ABI, which cannot take it.</summary>
        internal static IDisposable EnterPathIfSupported(string filename) =>
            DatabaseFileIdentity.SupportedFor(filename) ? EnterPath(filename) : null;
    }
}
