using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using LiteDB.Engine;

namespace LiteDB.Client.Shared
{
    // Cold-path admission only. No operation or cursor retains a reference.
    internal sealed partial class NativeAdmission : System.Runtime.ConstrainedExecution.CriticalFinalizerObject, IDisposable
    {
        internal static readonly object Gate = new object();
        private static readonly Dictionary<string, Entry> Entries = new Dictionary<string, Entry>();
        private Entry _entry;

        internal sealed class Entry
        {
            internal DatabaseFileLock File;
            internal string Path;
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

        private NativeAdmission(Entry entry) { _entry = entry; }
        internal string Identity => _entry.File.Identity;
        internal Entry RegistryKey => _entry;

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

        /// <summary>Takes native admission. With <paramref name="allowUnqualified"/> an unqualified volume returns
        /// null and the caller opens without it, as dev and 5.x did (D-23); otherwise it refuses before creating a file.</summary>
        internal static NativeAdmission Open(EngineSettings settings, bool shared, bool normalized = false, bool create = true,
            bool readOnlyFallback = false, bool allowUnqualified = false)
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
            using var pathGate = shared ? EnterPath(settings.Filename) : null;
            lock (Gate)
            {
                RebuildRecovery.EnsureAvailable(settings);
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) DatabaseVolumePolicy.RequireDatabaseMount(settings.Filename);
                DatabaseFileLock file = null;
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
                            readOnlyFallback: dataInodeFallback);
                    }
                    catch (FileNotFoundException) when (!settings.ReadOnly && create)
                    {
                        RebuildRecovery.EnsureAvailable(settings);
                        // Qualify the directory first: a refused create must not leave an empty file.
                        DatabaseVolumePolicy.RequireNativeDirectory(settings.Filename);
                        file = new DatabaseFileLock(settings.Filename, false, true, settings.Filename, qualify: false);
                    }
                    if (Entries.TryGetValue(file.Identity, out var entry))
                    {
                        if (entry.Shared != shared || (shared && entry.OneFile != settings.SharedOneFile) || !string.Equals(entry.Path, settings.Filename,
                            DatabaseFileIdentity.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                            throw new LocalConflictException("Incompatible local Direct/Shared access or database alias.");
                        if (entry.Faulted) throw new LocalConflictException("Native replacement failed. Close all local connections before reopening.");
                        var reference = new NativeAdmission(entry);
                        entry.References++;
                        return reference;
                    }
                    file.Admit(shared);
                    RebuildRecovery.EnsureAvailable(settings);
                    if (shared)
                    {
                        DatabasePathLock.Claim(file, settings.Filename);
                        ClaimFamily(file, settings.SharedOneFile);
                    }
                    using (var probe = new DatabaseFileLock(settings.Filename, true, false, settings.Filename, qualify: false, readOnlyFallback: dataInodeFallback))
                        if (probe.Identity != file.Identity || !probe.Conflicts(DatabaseFileLock.Admission))
                            throw new IOException("Filesystem did not enforce native database admission.");
                    entry = new Entry { File = file, Path = settings.Filename, Shared = shared, OneFile = settings.SharedOneFile, References = 1 };
                    Entries.Add(file.Identity, entry);
                    file = null;
                    return new NativeAdmission(entry);
                }
                catch (UnqualifiedStorageException) when (allowUnqualified)
                {
                    return null;
                }
                catch (AdmissionConflictException ex)
                {
                    throw MarkRefusedByAnotherProcess(new IOException("Database admission refused: another process holds incompatible Direct/Shared access. " + ex.Message, ex));
                }
                catch (LocalConflictException ex)
                {
                    // The holder is this process: say so, never "another process".
                    throw new IOException("Database admission refused: this process still has the database open in another mode or " +
                        "under another path (a connection, an open result, or a Shared close still finishing after Dispose). " + ex.Message, ex);
                }
                catch (IOException ex) when (!(ex is FileNotFoundException) && !(ex is DirectoryNotFoundException))
                {
                    // Never says "another process". Marked as before (bounded linger handoff), except unqualified storage.
                    var refusal = new IOException("Database admission refused: " +
                        (ex is UnqualifiedStorageException && shared && settings.SharedOneFile ? OneFileUnqualified : ex.Message), ex);
                    throw ex is UnqualifiedStorageException ? refusal : MarkRefusedByAnotherProcess(refusal);
                }
                finally { file?.Dispose(); }
            }
        }

        private static void ClaimFamily(DatabaseFileLock file, bool oneFile)
        {
            // Claim before probing: unlike concurrent claimants cannot both pass.
            file.Lock(oneFile ? DatabaseFileLock.MappedFamily : DatabaseFileLock.Family, false);
            if (file.Conflicts(oneFile ? DatabaseFileLock.Family : DatabaseFileLock.MappedFamily))
                throw new AdmissionConflictException("Incompatible Shared coordination ABI family; stop all participants before switching.");
        }

        // The caller also owns the path mutex. Conversion proves absence of every
        // remote Direct/Shared participant, including an idle legacy facade.
        internal IDisposable ExclusiveOffline()
        {
            lock (Gate)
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
        /// The caller owns the path mutex. Whether any other process still holds this database's native
        /// admission: this process's shared admission is converted to exclusive, without waiting
        /// (<see cref="TryConvertExclusive"/>), and back. A Shared participant that leaves drops its
        /// coordination lock (DMS) before its native admission, so a maintenance that just became the only
        /// participant can still meet the leaver here (Shared linger exclusive handoff, design 7.4).
        /// </summary>
        internal bool TryProbeExclusive()
        {
            lock (Gate)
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
        // that window, including a Direct or alias opener the path mutex does not fence, the only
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
            lock (Gate)
            {
                this.EnsureValid();
                var reference = new NativeAdmission(_entry);
                _entry.References++;
                return reference;
            }
        }

        internal void EnsureValid()
        {
            var entry = _entry;
            if (entry == null) throw new ObjectDisposedException(nameof(NativeAdmission));
            if (entry.Faulted) throw new IOException("Native replacement failed. Close all local connections before reopening.");
        }

        ~NativeAdmission() { this.Dispose(); }

        public void Dispose()
        {
            GC.SuppressFinalize(this);
            var entry = Interlocked.Exchange(ref _entry, null);
            if (entry == null) return;
            lock (Gate)
            {
                if (--entry.References != 0) return;
                Entries.Remove(entry.File.Identity);
                entry.File.Dispose();
            }
        }

        /// <summary>
        /// Bind a one-file authority's coordination file to this process's admission of the data
        /// file (<see cref="DatabaseCoordinationLock"/>). Held until the authority closes, and moved
        /// with the admission when a replacement installs a new data inode.
        /// </summary>
        internal static IDisposable BindCoordination(string identity, string coordination)
        {
            lock (Gate)
            {
                if (!Entries.TryGetValue(identity, out var entry) || !entry.Shared)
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
                lock (Gate)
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

        internal static IDisposable EnterPath(string filename) =>
            new PathMutex(DatabaseFileIdentity.CanonicalPath(filename));

        private sealed class PathMutex : IDisposable
        {
            private readonly Mutex _mutex;
            internal PathMutex(string filename)
            {
                _mutex = SharedMutexFactory.Create("LiteDB.Admission.Path." + SharedMutexNameFactory.CreateUsingSha1(filename));
                try
                {
                    try { if (!SharedNamedMutexWait.WaitOne(_mutex, TimeSpan.FromSeconds(5))) throw new IOException("Database admission is busy; retry opening."); }
                    catch (AbandonedMutexException) { }
                }
                catch { _mutex.Dispose(); throw; }
            }
            public void Dispose() { try { _mutex.ReleaseMutex(); } finally { _mutex.Dispose(); } }
        }

        // Called before the recovery marker permits any rename. The path mutex
        // fences openers across the missing-name interval, and both inodes are locked.
        internal static Replacement LockReplacement(EngineSettings settings, string candidate)
        {
            // D-23: a file open without native admission has no entry to rekey, and its platform
            // may not support the native calls below. Rebuild installs as it did before v6.
            if (settings.NativeAdmissionOff != null) return new Replacement(null, null, null);
            var path = EnterPath(settings.Filename);
            DatabaseFileLock replacement = null;
            Entry upgraded = null, fenced = null;
            try
            {
                lock (Gate)
                {
                    using var identity = new DatabaseFileLock(settings.Filename, true, false);
                    if (!Entries.TryGetValue(identity.Identity, out var entry))
                        return new Replacement(path, null, null);
                    // D-24 lets read-only Direct processes share this admission. A replacement
                    // would leave their open descriptors on the old inode, serving a stale view,
                    // so it requires that no other process holds the database (AS2-XPROC-1).
                    // Windows can convert a read-only handle's admission like a Shared one.
                    var readOnlyDirect = !entry.Shared && entry.File.ReadOnly;
                    if (entry.Shared || (readOnlyDirect && DatabaseFileIdentity.Windows))
                    {
                        if (!TryConvertExclusive(entry))
                            throw DatabaseFileLock.Busy("Database replacement requires all other processes closed: another process holds native database admission.");
                        upgraded = entry;
                    }
                    else if (readOnlyDirect)
                    {
                        FenceReadOnlyDirect(entry);
                        fenced = entry;
                    }
                    replacement = new DatabaseFileLock(candidate, false, false);
                    replacement.Lock(DatabaseFileLock.Admission, true);
                    var result = new Replacement(path, entry, replacement, upgraded != null, fenced != null);
                    replacement = null;
                    upgraded = null;
                    fenced = null;
                    return result;
                }
            }
            catch
            {
                try
                {
                    replacement?.Dispose();
                    upgraded?.File.Downgrade(DatabaseFileLock.Admission);
                    fenced?.File.Unlock(DatabaseFileLock.SharedParticipant);
                }
                finally { path.Dispose(); }
                throw;
            }
        }

        // Unix read-only descriptors cannot take a write lock, so a read-only Direct entry
        // cannot convert its admission to exclusive. Hold the Shared-participant byte (a read
        // lock) instead: a new read-only Direct opener takes Admission and then probes that
        // byte, and a new Shared opener probes this entry's read-only Direct marker, so both
        // refuse. Then no other holder of Admission may remain. Each side publishes before it
        // probes, so a racing opener and this replacement cannot both succeed.
        private static void FenceReadOnlyDirect(Entry entry)
        {
            entry.File.Lock(DatabaseFileLock.SharedParticipant, false);
            bool others;
            try { others = entry.File.Conflicts(DatabaseFileLock.Admission); }
            catch
            {
                entry.File.Unlock(DatabaseFileLock.SharedParticipant);
                throw;
            }
            if (!others) return;
            entry.File.Unlock(DatabaseFileLock.SharedParticipant);
            throw new IOException("Database replacement requires all other processes closed: another read-only Direct process holds the database.");
        }

        internal sealed class Replacement : IDisposable
        {
            private readonly IDisposable _path;
            private readonly Entry _entry;
            private readonly DatabaseFileLock _replacement;
            // The old admission was converted to exclusive (Shared, or read-only Direct on
            // Windows), or fenced with the Shared-participant byte (read-only Direct on Unix).
            private readonly bool _converted, _fenced;
            internal Exception PrimaryFailure;
            internal bool Published;
            internal Replacement(IDisposable path, Entry entry, DatabaseFileLock replacement, bool converted = false, bool fenced = false)
            { _path = path; _entry = entry; _replacement = replacement; _converted = converted; _fenced = fenced; }
            public void Dispose()
            {
                try
                {
                    if (_entry == null) return;
                    lock (Gate)
                    {
                        if (FileHelper.ExistsOrThrow(_entry.Path))
                        {
                            using var live = new DatabaseFileLock(_entry.Path, true, false);
                            if (live.Identity == _replacement.Identity)
                            {
#if DEBUG || TESTING
                                ReplacementStage?.Invoke(_entry.Path, "before-rekey");
#endif
                                Entries.Remove(_entry.File.Identity);
#if DEBUG || TESTING
                                ReplacementStage?.Invoke(_entry.Path, "old-identity-removed");
#endif
                                _entry.File.Dispose();
                                _entry.File = _replacement;
#if DEBUG || TESTING
                                ReplacementStage?.Invoke(_entry.Path, "replacement-assigned");
#endif
                                Entries.Add(_replacement.Identity, _entry);
#if DEBUG || TESTING
                                ReplacementStage?.Invoke(_entry.Path, "replacement-published");
#endif
                                if (_entry.Shared)
                                {
                                    // Read-only Direct probes this byte (D-24); exclusive admission still fences openers.
                                    _replacement.Lock(DatabaseFileLock.SharedParticipant, false);
                                    DatabasePathLock.Claim(_replacement, _entry.Path);
                                    ClaimFamily(_replacement, _entry.OneFile);
                                    // Live authorities keep their coordination file: bind it to the
                                    // new inode before admission is shared again.
                                    if (_entry.CoordinationUsers > 0)
                                    {
                                        _entry.CoordinationPoint = DatabaseCoordinationLock.Claim(_replacement, _entry.Coordination);
                                        _entry.CoordinationFile = _replacement;
                                    }
                                    _replacement.Downgrade(DatabaseFileLock.Admission);
                                }
                                return;
                            }
                        }
                        _replacement.Dispose();
                        if (_converted) _entry.File.Downgrade(DatabaseFileLock.Admission);
                        if (_fenced) _entry.File.Unlock(DatabaseFileLock.SharedParticipant);
                    }
                }
                catch (Exception error)
                {
                    if (_entry != null) _entry.Faulted = true;
                    if (PrimaryFailure != null)
                    {
                        var previous = PrimaryFailure.Data[RebuildService.RollbackErrorsDataKey] as AggregateException;
                        PrimaryFailure.Data[RebuildService.RollbackErrorsDataKey] = previous == null
                            ? new AggregateException(error) : new AggregateException(previous, error);
                        return;
                    }
                    if (Published) error.Data[RebuildService.LiveStateDataKey] = RebuildService.LiveStateReplacement;
                    throw;
                }
                finally { _path?.Dispose(); }
            }
        }

        private sealed class LocalConflictException : IOException
        {
            internal LocalConflictException(string message) : base(message) { }
        }
    }
}
