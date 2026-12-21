using System;
using System.IO;
using LiteDB.Engine;

namespace LiteDB.Client.Shared
{
    // Registry entries, and the unlocked entries of storage that holds no native admission (D-23).
    internal sealed partial class NativeAdmission
    {
        internal sealed class Entry
        {
            // Null for an unlocked entry: the process host shares one core, but no OS lock excludes other processes.
            internal DatabaseFileLock File;
            // The registry key: the file identity, or the canonical path where identities are unstable (FAT)
            // or unavailable (unlocked entries).
            internal string Key;
            internal string Path;
            // Why an unlocked entry holds no native admission ($database.nativeAdmissionOff).
            internal string OffReason;
            internal bool Shared, OneFile;
            internal volatile bool Faulted;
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

        private static string KeyOf(DatabaseFileLock file) => file.Volume?.UnstableIdentity == true ? PathKey(file.Path) : file.Identity;

        private static string PathKey(string path) => "path:" + (DatabaseFileIdentity.Windows ? path.ToUpperInvariant() : path);

        // Shared one-file binds its coordination by the data file's identity, which keys most entries.
        private static Entry FindByIdentity(string identity)
        {
            if (Entries.TryGetValue(identity, out var entry)) return entry;
            foreach (var candidate in Entries.Values)
                if (candidate.File != null && candidate.File.Identity == identity) return candidate;
            return null;
        }

        /// <summary>
        /// The open's own lock must exclude a fresh open file description of the file: F_OFD_GETLK must report it,
        /// and a writer's trial lock must be refused (<see cref="DatabaseFileLock.TrialRefused"/>). Otherwise the
        /// storage does not enforce locks and is treated like unqualified storage.
        /// </summary>
        private static void RequireEnforced(DatabaseFileLock file, string path, bool exclusive, bool dataInodeFallback)
        {
            using var probe = new DatabaseFileLock(path, true, false, path, qualify: false, readOnlyFallback: dataInodeFallback);
            if (probe.Identity != file.Identity) throw new IOException("Database file changed during admission; retry opening.");
            if (!probe.Conflicts(DatabaseFileLock.Admission) || !file.TrialRefused(probe, exclusive))
                throw new UnqualifiedStorageException(path, file.Volume, UnqualifiedStorageException.IgnoredLocksReason);
        }

        /// <summary>
        /// The opt-in (Admission=unsafe-shared-storage) on storage that cannot hold native admission. Called
        /// with <see cref="Gate"/> held. A Shared open returns null and keeps the legacy protocol; a Direct open
        /// gets an unlocked entry, so facades of this process still share one host.
        /// </summary>
        private static NativeAdmission OpenUnqualified(EngineSettings settings, bool shared, UnqualifiedStorageException storage)
        {
            var reason = UnsafeSharedStorage + ": " + storage.Volume + ", " + storage.Reason;
            AdmissionDiagnostics.UnsafeStorage(settings.Filename, storage.Volume.ClassName, storage.Volume.FileSystem, storage.Reason);
            settings.NativeAdmissionOff = reason;
            return shared ? null : OpenUnlocked(settings, reason);
        }

        /// <summary>A Direct open on a platform without the native lock ABI: an unlocked entry, no native call.</summary>
        internal static NativeAdmission OpenPlatformUnlocked(EngineSettings settings, string reason)
        {
            lock (Gate) return OpenUnlocked(settings, reason);
        }

        private static NativeAdmission OpenUnlocked(EngineSettings settings, string reason)
        {
            var key = PathKey(settings.Filename);
            if (Entries.TryGetValue(key, out var entry))
            {
                if (entry.Shared || entry.File != null) throw new LocalConflictException("Incompatible local Direct/Shared access or database alias.");
                if (entry.Faulted) throw new IOException("Native replacement failed. Close all local connections before reopening.");
                entry.References++;
                return new NativeAdmission(entry);
            }
            entry = new Entry { Key = key, Path = settings.Filename, OffReason = reason, References = 1 };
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
            if (PlatformFailure(settings.Filename) != null)
            {
                RequirePlatformStorage(settings);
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
            AdmissionDiagnostics.UnsafeStorage(path, volume.ClassName, volume.FileSystem, storage.Reason);
        }

        /// <summary>The path fence, except on a platform without the native ABI, which cannot take it.</summary>
        internal static IDisposable EnterPathIfSupported(string filename) =>
            DatabaseFileIdentity.PlatformSupported ? EnterPath(filename) : null;
    }
}
