using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    // Cold-path admission only. No operation or cursor retains a reference.
    internal sealed partial class NativeAdmission : System.Runtime.ConstrainedExecution.CriticalFinalizerObject, IDisposable
    {
        internal static readonly object Gate = new object();
        private static readonly Dictionary<string, Entry> Entries = new Dictionary<string, Entry>();
        private Entry _entry;

        private NativeAdmission(Entry entry) { _entry = entry; }
        internal string Identity => _entry.File.Identity;
        internal Entry RegistryKey => _entry ?? _named;

#if DEBUG || TESTING
        internal static Action<string, string> ReplacementStage;
        /// <summary>
        /// Test hook: runs on the converting thread at the point where a shared admission is converted to
        /// exclusive (TryConvertExclusive). On Windows that is inside the unlock/relock window.
        /// </summary>
        [ThreadStatic] internal static Action<string> ConversionWindow;
#endif

        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        private static void InConversionWindow(string path)
        {
#if DEBUG || TESTING
            ConversionWindow?.Invoke(path);
#endif
        }

        // The data file decides: with a custom LogStream or TempStream the engine still
        // writes, checkpoints, rebuilds and replaces the physical data file, so it needs
        // admission. Only a custom DataStream makes the engine independent of the file.
        internal static bool IsFile(EngineSettings settings) => settings.DataStream == null &&
            !string.IsNullOrEmpty(settings.Filename) && settings.Filename != ":memory:" && settings.Filename != ":temp:";

        internal static void Normalize(EngineSettings settings)
        {
            var original = System.IO.Path.GetFullPath(settings.Filename);
            var canonical = DatabaseFileIdentity.CanonicalPath(original);
            if (AliasHasSeparateLog(original, canonical))
                throw new IOException("Database alias has a separate WAL. Recover the matching data/WAL pair before opening.");
            settings.Filename = canonical;
            // Alias/WAL validation above performs additional filesystem work. Revalidate
            // in that case; only an unchanged path has an adjacent canonical proof.
            RebuildRecovery.EnsureAvailable(settings, original == canonical ? canonical : null);
        }

        /// <summary>
        /// The filename is a link to a data file in another place (not a linked directory) and a WAL sits next to
        /// the link that is not the data file's own WAL. An open through such an alias is refused (the pair is ambiguous).
        /// </summary>
        internal static bool AliasHasSeparateLog(string original, string canonical)
        {
            if (original == canonical) return false;
            var parentResolved = System.IO.Path.Combine(DatabaseFileIdentity.CanonicalPath(System.IO.Path.GetDirectoryName(original)),
                System.IO.Path.GetFileName(original));
            var aliasLog = FileHelper.GetLogFile(original);
            return parentResolved != canonical && FileHelper.ExistsOrThrow(aliasLog) &&
                DatabaseFileIdentity.CanonicalPath(aliasLog) != DatabaseFileIdentity.CanonicalPath(FileHelper.GetLogFile(canonical));
        }

        internal static void NormalizeSharedNamespace(EngineSettings settings)
        {
            if (settings.Filename == ":memory:" || settings.Filename == ":temp:") return;
            settings.Filename = System.IO.Path.GetFullPath(settings.Filename);
            // Caller FileStreams use the same mutex namespace as physical-file peers,
            // including parents reached through a symlink (Darwin /var, for example).
            if (settings.DataStream is FileStream || settings.LogStream is FileStream)
                settings.Filename = DatabaseFileIdentity.CanonicalPath(settings.Filename);
        }

        /// <summary>Takes native admission. Storage that cannot hold it refuses before creating a file, unless the
        /// settings opt in (Admission=unsafe-shared-storage) and <paramref name="allowUnqualified"/>: then the open
        /// gets an unlocked entry, which only this process knows (<see cref="Unlocked"/>), with
        /// <see cref="EngineSettings.NativeAdmissionOff"/> set (D-23).</summary>
        internal static NativeAdmission Open(EngineSettings settings, bool shared, bool normalized = false, bool create = true,
            bool readOnlyFallback = false, bool allowUnqualified = false, bool protectedReads = false)
        {
            // Darwin keeps admission in a sibling lock file. A read-only Direct open, and the legacy
            // read-only fallback of a default Shared open (readOnlyFallback), may use the data inode
            // instead when that file cannot be created and the data file has no write bits.
            var dataInodeFallback = settings.ReadOnly && (!shared || (readOnlyFallback && !settings.Upgrade && !settings.SharedOneFile));
            if (!normalized) Normalize(settings);
#if NET8_0_OR_GREATER
            // Local idle owners can relinquish synchronously before incompatible
            // admission. Never call teardown while holding the native registry gate.
            // Callers may hold process-wide gates here: never wait for a close, and a drain
            // started from here never runs the post-detach sweep (its bootstrap wait).
            if (!shared || !settings.SharedOneFile)
                SharedParticipantRegistry.ReleaseIdleForOpen(settings.Filename, waitForClose: false, waitForIdleClose: false);
#endif
            // A Shared create takes the path fence's lock file: refuse unqualified storage first, as Direct does.
            if (shared) RefuseUnqualifiedCreate(settings, create, allowUnqualified);
            using var pathGate = shared ? EnterOpenPath(settings.Filename, settings.ReadOnly, create) : null;
            NativeAdmission admission;
            do admission = TryOpen(settings, shared, create, allowUnqualified, dataInodeFallback, protectedReads, pathGate);
            while (admission == null);
            return admission;
        }

        // Every replacement of an admitted file by this process. Under Gate.
        private static int _replacements;

        /// <summary>
        /// Every open and close of this process waits for <see cref="Gate"/>, also those of other databases. So what can
        /// hang on a share whose server does not answer comes before it: looking at the path, opening the file and
        /// classifying its storage. Inside, only files on qualified local storage are touched. Null when this process
        /// replaced a database file meanwhile: the opened file may be the old one, so open again. (A creator needs no such
        /// look: it holds the path fence, which every creator and every replacement takes.)
        /// </summary>
        private static NativeAdmission TryOpen(EngineSettings settings, bool shared, bool create, bool allowUnqualified, bool dataInodeFallback, bool protectedReads, PathFence pathGate)
        {
            var replacements = Volatile.Read(ref _replacements);
            RebuildRecovery.EnsureAvailable(settings);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) DatabaseVolumePolicy.RequireDatabaseMount(settings.Filename);
            DatabaseFileLock file = null;
            StorageVolume directory = null;
            try
            {
                // Read-only Direct uses a read descriptor and a two-range
                // handshake on Unix; Windows can lock exclusively with GENERIC_READ.
                try
                {
                    // Explicit Shared upgrade needs exclusive OFD admission;
                    // ordinary read-only opens retain a read descriptor.
                    file = new DatabaseFileLock(settings.Filename,
                        settings.ReadOnly && (!shared || !settings.Upgrade), false, settings.Filename,
                        readOnlyFallback: dataInodeFallback, admission: true);
                }
                catch (FileNotFoundException) when (!settings.ReadOnly && create)
                {
                    // The database existed when the fence was taken without its lock file: it is being replaced.
                    if (pathGate != null && !pathGate.FencesCreation) throw PathBusy();
                    // Qualify the directory first: a refused create must not leave an empty file.
                    directory = DatabaseVolumePolicy.QualifyDirectory(settings.Filename);
                }
                using (UninterruptedLock.Enter(Gate))
                {
                    // A refused file gives its locks back before another open of this process can meet them.
                    try { return replacements == _replacements ? Register(settings, shared, create, dataInodeFallback, protectedReads, pathGate, directory, ref file) : null; }
                    finally { file?.Dispose(); }
                }
            }
            catch (UnqualifiedStorageException ex) when (allowUnqualified && settings.Admission == AdmissionMode.UnsafeSharedStorage)
            {
                return OpenUnqualified(settings, shared, ex);
            }
            catch (AdmissionConflictException ex) { throw RefusedByOther(ex, file); }
            catch (LocalConflictException ex) when (ex.Message.StartsWith(FolderRule, StringComparison.Ordinal))
            {
                throw new IOException("Database admission refused: " + ex.Message, ex);
            }
            catch (LocalConflictException ex) { throw RefusedByThisProcess(ex); }
            catch (IOException ex) when (!(ex is FileNotFoundException) && !(ex is DirectoryNotFoundException))
            {
                // Never says "another process". Marked as before (bounded linger handoff), except unqualified storage.
                var refusal = new IOException("Database admission refused: " + ex.Message +
                    (ex is UnqualifiedStorageException && shared && settings.SharedOneFile ? " " + OneFileUnqualified : ""), ex);
                throw ex is UnqualifiedStorageException ? refusal : MarkRefusedByAnotherProcess(refusal);
            }
        }

        /// <summary>Under <see cref="Gate"/>: joins the entry of <paramref name="file"/>, or takes its locks and enters it
        /// (<paramref name="file"/> is null then). A missing file is created in the qualified <paramref name="directory"/>.</summary>
        private static NativeAdmission Register(EngineSettings settings, bool shared, bool create, bool dataInodeFallback, bool protectedReads, PathFence pathGate, StorageVolume directory, ref DatabaseFileLock file)
        {
            if (shared && !settings.SharedOneFile) FollowOldEntry(settings, pathGate, create);
            if (file == null)
            {
                RefuseRenamedHost(settings.Filename);
                RequireNoOldFile(settings.Filename, null);
                RebuildRecovery.EnsureAvailable(settings);
                file = new DatabaseFileLock(settings.Filename, false, true, settings.Filename, qualify: false, volume: directory, admission: true);
            }
            Entries.TryGetValue(KeyOf(file), out var entry);
            RequireOwnPath(file, entry);
            if (entry == null && !file.FolderKeyed) RequireNoOldFile(settings.Filename, file.Identity);
            if (entry != null)
            {
                // A folder-keyed host is matched by its file's current name (RequireOwnPath), not by the spelling
                // its first opener typed (D-33: a creator's path keeps the typed name).
                if (entry.Shared != shared || (shared && (entry.OneFile != settings.SharedOneFile || entry.ProtectedReads != protectedReads)) || (entry.Folder == null && !string.Equals(entry.Path, settings.Filename,
                    DatabaseFileIdentity.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                    throw new LocalConflictException("Incompatible local Direct/Shared access or database alias.")
                        { PreviousPath = entry.OneFile && entry.Path != settings.Filename ? entry.Path : null };
                if (entry.Faulted) throw new LocalConflictException("Native replacement failed. Close all local connections before reopening.");
                if (!shared && entry.ReadOnly != settings.ReadOnly) return NamedOnly(entry);
                if (NeedsWritableLock(entry, file))
                {
                    MoveLocks(entry, file);
                    file = null;
                }
                // Last: its finalizer gives back a reference, also one that was never counted.
                var reference = new NativeAdmission(entry);
                entry.References++;
                return reference;
            }
            var folder = HeldFolder(file);
            var candidate = folder != null && settings.RebuildCandidate && !shared && (folder.Shared > 0 || folder.Writers > 0);
            if (folder != null)
            {
                RebuildRecovery.EnsureAvailable(settings);
                Join(folder, file, shared, candidate);
            }
            else
            {
                try { file.Admit(shared); }
                catch (IOException error) when (DatabaseFileLock.LocksUnsupported(error))
                {
                    throw new UnqualifiedStorageException(settings.Filename, file.Volume, UnqualifiedStorageException.UnsupportedLocksReason);
                }
                RebuildRecovery.EnsureAvailable(settings);
                if (shared)
                {
                    // D-33: on the directory's lock file another path is another database of the directory.
                    try { DatabasePathLock.Claim(file, settings.Filename); }
                    catch (IOException error) when (file.FolderKeyed && !(error is AdmissionConflictException))
                    {
                        throw new AdmissionConflictException(error.Message);
                    }
                    // Under the database mutex both protocols are the same: such a reader belongs to neither.
                    if (!protectedReads) ClaimFamily(file, settings.SharedOneFile);
                }
                RequireEnforced(file, settings.Filename, !shared && !file.ReadOnly, dataInodeFallback);
            }
            entry = new Entry { File = file, Key = KeyOf(file), Path = settings.Filename, Shared = shared, ReadOnly = !shared && file.ReadOnly, OneFile = settings.SharedOneFile, ProtectedReads = protectedReads, References = 1, Candidate = candidate };
            Entries.Add(entry.Key, entry);
            if (file.FolderKeyed) Enter(entry);
            file = null;
            return new NativeAdmission(entry);
        }

        /// <summary>Whether connections of this process read the file without taking part in its coordination.</summary>
        internal static bool HasProtectedReaders(string canonicalPath)
        {
            lock (Gate)
            {
                foreach (var entry in Entries.Values)
                    if (entry.ProtectedReads && string.Equals(entry.Path, canonicalPath,
                        DatabaseFileIdentity.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return true;
                return false;
            }
        }

        private static void ClaimFamily(DatabaseFileLock file, bool oneFile)
        {
            // Claim before probing: unlike concurrent claimants cannot both pass.
            file.Lock(oneFile ? DatabaseFileLock.MappedFamily : DatabaseFileLock.Family, false);
            if (file.Conflicts(oneFile ? DatabaseFileLock.Family : DatabaseFileLock.MappedFamily))
                throw new AdmissionConflictException("Incompatible Shared coordination ABI family; stop all participants before switching. " +
                    "A .NET Framework, netstandard2.0 or 32-bit process next to a 64-bit .NET 8+ process needs Shared One File=false in the .NET 8+ process.");
        }

        // The caller also owns the path fence. Conversion proves absence of every
        // remote Direct/Shared participant, including an idle legacy facade.
        internal IDisposable ExclusiveOffline()
        {
            using (UninterruptedLock.Enter(Gate))
            {
                EnsureValid();
                // Facade, transient registry probe, and initializing table.
                if (_entry.References > 3)
                    throw new IOException("Offline coordination upgrade requires all other local facades closed.");
                bool converted;
                try { converted = TryConvertExclusive(_entry); }
                catch (IOException error) { MarkRefusedByAnotherProcess(error); throw; }
                if (!converted)
                    throw MarkRefusedByAnotherProcess(DatabaseFileLock.Busy("Offline coordination upgrade requires all other processes closed: another process holds native database admission."));
                return new OfflineLease(_entry.File);
            }
        }

        /// <summary>
        /// The caller owns the path fence. Whether any other process still holds this database's native
        /// admission: this process's shared admission is converted to exclusive, without waiting
        /// (<see cref="TryConvertExclusive"/>), and back. A Shared participant that leaves drops its
        /// coordination lock (DMS) before its native admission, so a maintenance that just became the only
        /// participant can still meet the leaver here (Shared linger exclusive handoff, design 7.4).
        /// </summary>
        internal bool TryProbeExclusive()
        {
            using (UninterruptedLock.Enter(Gate))
            {
                EnsureValid();
                if (!_entry.Shared) return true;
                if (!TryConvertExclusive(_entry)) return false;
                _entry.File.Downgrade(DatabaseFileLock.Admission);
                return true;
            }
        }

        // Converts the entry's shared admission to exclusive without waiting; false leaves it shared.
        // An OFD conversion (Linux, macOS) is atomic, and a refused one keeps the read lock. Windows
        // cannot convert a range in place: it drops and retakes Admission while it holds Pending
        // exclusively, which every admission passes (DatabaseFileLock.Admit). So no opener can start in
        // that window, including a Direct or alias opener the path fence does not cover, the only
        // conflicts are holders that were already shared, and restoring the shared lock cannot conflict.
        // If admission is lost anyway, the entry faults: no local reference may keep using storage.
        private static bool TryConvertExclusive(Entry entry)
        {
            var file = entry.File;
            if (!DatabaseFileIdentity.Windows)
            {
                InConversionWindow(entry.Path);
                return file.TryLock(DatabaseFileLock.Admission, true);
            }
            if (!file.TryLock(DatabaseFileLock.Pending, true)) return false;
            try
            {
                file.Unlock(DatabaseFileLock.Admission);
                var held = false;
                try
                {
                    InConversionWindow(entry.Path);
                    var exclusive = file.TryLock(DatabaseFileLock.Admission, true);
                    if (!exclusive) file.Lock(DatabaseFileLock.Admission, false);
                    held = true;
                    return exclusive;
                }
                finally { if (!held) entry.Faulted = true; }
            }
            finally { file.Unlock(DatabaseFileLock.Pending); }
        }

        private sealed class OfflineLease : IDisposable
        {
            private readonly DatabaseFileLock _file;
            internal OfflineLease(DatabaseFileLock file) { _file = file; }
            public void Dispose() { _file.Downgrade(DatabaseFileLock.Admission); }
        }

        internal NativeAdmission Retain()
        {
            using (UninterruptedLock.Enter(Gate))
            {
                this.EnsureValid();
                var reference = new NativeAdmission(_entry);
                _entry.References++;
                return reference;
            }
        }

        internal void EnsureValid()
        {
            var entry = RegistryKey;
            if (entry == null) throw new ObjectDisposedException(nameof(NativeAdmission));
            if (entry.Faulted) throw new IOException("Native replacement failed. Close all local connections before reopening.");
        }

        ~NativeAdmission() { this.Dispose(); }

        public void Dispose()
        {
            GC.SuppressFinalize(this);
            var entry = Interlocked.Exchange(ref _entry, null);
            if (entry == null) return;
            using (UninterruptedLock.Enter(Gate))
            {
                if (--entry.References != 0) return;
                // A failed replacement can leave a key that another file's entry uses now.
                if (Entries.TryGetValue(entry.Key, out var current) && current == entry) Entries.Remove(entry.Key);
                try { Release(entry); }
                finally { entry.Stranded?.Dispose(); }
            }
        }

        /// <summary>
        /// Bind a one-file authority's coordination file to this process's admission of the data
        /// file (<see cref="DatabaseCoordinationLock"/>). Held until the authority closes, and moved
        /// with the admission when a replacement installs a new data inode.
        /// </summary>
        internal static IDisposable BindCoordination(string identity, string coordination)
        {
            using (UninterruptedLock.Enter(Gate))
            {
                var entry = FindByIdentity(identity, coordination);
                if (entry == null || !entry.Shared)
                    throw new IOException("Shared coordination has no matching native admission; retry opening.");
                if (entry.Faulted) throw new IOException("Native replacement failed. Close all local connections before reopening.");
                if (entry.CoordinationUsers > 0)
                {
                    // Our own description never conflicts with itself: compare in process.
                    if (entry.Coordination != coordination) throw DatabaseCoordinationLock.Split(entry.Path);
                }
                else
                {
                    entry.CoordinationPoint = DatabaseCoordinationLock.Claim(entry.File, coordination);
                    entry.CoordinationFile = entry.File;
                    entry.Coordination = coordination;
                }
                entry.CoordinationUsers++;
                return new CoordinationBinding(entry);
            }
        }

        private sealed class CoordinationBinding : IDisposable
        {
            private Entry _entry;
            internal CoordinationBinding(Entry entry) { _entry = entry; }
            public void Dispose()
            {
                var entry = Interlocked.Exchange(ref _entry, null);
                if (entry == null) return;
                using (UninterruptedLock.Enter(Gate))
                {
                    if (--entry.CoordinationUsers != 0) return;
                    entry.Coordination = null;
                    var holder = entry.CoordinationFile;
                    entry.CoordinationFile = null;
                    // A closed admission, or a replaced file, released its locks with its descriptor.
                    if (entry.References > 0 && holder != null && holder == entry.File) holder.Unlock(entry.CoordinationPoint);
                }
            }
        }

        private sealed class LocalConflictException : IOException
        {
            internal LocalConflictException(string message) : base(message) { }
            internal string PreviousPath;
        }
    }
}
