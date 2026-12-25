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
            internal bool Shared;
            internal volatile bool Faulted;
            internal int References;
        }

        private NativeAdmission(Entry entry) { _entry = entry; }
        internal string Identity => _entry.File.Identity;
        internal Entry RegistryKey => _entry;

#if DEBUG || TESTING
        internal static Action<string, string> ReplacementStage;
#endif

        // The data file decides: with a custom LogStream or TempStream the engine still
        // writes, checkpoints, rebuilds and replaces the physical data file, so it needs
        // admission. Only a custom DataStream makes the engine independent of the file.
        internal static bool IsFile(EngineSettings settings) => settings.DataStream == null &&
            !string.IsNullOrEmpty(settings.Filename) && settings.Filename != ":memory:" && settings.Filename != ":temp:";

        internal static void Normalize(EngineSettings settings)
        {
            var original = System.IO.Path.GetFullPath(settings.Filename);
            RebuildRecovery.EnsureAvailable(settings);
            var canonical = DatabaseFileIdentity.CanonicalPath(original);
            if (original != canonical)
            {
                var parentResolved = System.IO.Path.Combine(DatabaseFileIdentity.CanonicalPath(System.IO.Path.GetDirectoryName(original)),
                    System.IO.Path.GetFileName(original));
                var aliasLog = FileHelper.GetLogFile(original);
                if (parentResolved != canonical && FileHelper.ExistsOrThrow(aliasLog) &&
                    DatabaseFileIdentity.CanonicalPath(aliasLog) != DatabaseFileIdentity.CanonicalPath(FileHelper.GetLogFile(canonical)))
                    throw new IOException("Database alias has a separate WAL. Recover the matching data/WAL pair before opening.");
            }
            settings.Filename = canonical;
        }

        /// <summary>Takes native admission. With <paramref name="allowUnqualified"/> an unqualified volume returns
        /// null and the caller opens without it, as dev and 5.x did (D-23); otherwise it refuses before creating a file.</summary>
        internal static NativeAdmission Open(EngineSettings settings, bool shared, bool normalized = false, bool create = true,
            bool allowUnqualified = false)
        {
            if (!normalized) Normalize(settings);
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
                        file = new DatabaseFileLock(settings.Filename, settings.ReadOnly, false, settings.Filename, readOnlyFallback: !shared && settings.ReadOnly);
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
                        if (entry.Shared != shared || !string.Equals(entry.Path, settings.Filename,
                            DatabaseFileIdentity.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                            throw new IOException("Incompatible local Direct/Shared access or database alias.");
                        if (entry.Faulted) throw new IOException("Native replacement failed. Close all local connections before reopening.");
                        var reference = new NativeAdmission(entry);
                        entry.References++;
                        return reference;
                    }
                    file.Admit(shared);
                    RebuildRecovery.EnsureAvailable(settings);
                    if (shared) DatabasePathLock.Claim(file, settings.Filename);
                    using (var probe = new DatabaseFileLock(settings.Filename, true, false, settings.Filename, qualify: false, readOnlyFallback: !shared && settings.ReadOnly))
                        if (probe.Identity != file.Identity || !probe.Conflicts(DatabaseFileLock.Admission))
                            throw new IOException("Filesystem did not enforce native database admission.");
                    entry = new Entry { File = file, Path = settings.Filename, Shared = shared, References = 1 };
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
                    throw new IOException("Database admission refused: another process holds incompatible Direct/Shared access. " + ex.Message, ex);
                }
                catch (IOException ex) when (!(ex is FileNotFoundException) && !(ex is DirectoryNotFoundException))
                {
                    // No other process is involved: say what failed, never "another process".
                    throw new IOException("Database admission refused: " + ex.Message, ex);
                }
                finally { file?.Dispose(); }
            }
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
                    try { if (!_mutex.WaitOne(TimeSpan.FromSeconds(5))) throw new IOException("Database admission is busy; retry opening."); }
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
                    var readOnlyDirect = !entry.Shared && entry.File.ReadOnly;
                    var convert = entry.Shared || (readOnlyDirect && DatabaseFileIdentity.Windows);
                    if (convert)
                    {
                        if (DatabaseFileIdentity.Windows) entry.File.Unlock(DatabaseFileLock.Admission);
                        try { entry.File.Lock(DatabaseFileLock.Admission, true); }
                        catch (Exception error)
                        {
                            if (DatabaseFileIdentity.Windows) entry.File.Lock(DatabaseFileLock.Admission, false);
                            if (readOnlyDirect && error is AdmissionConflictException)
                                throw new AdmissionConflictException("Database replacement requires all other processes closed: another process holds native database admission.", error.HResult);
                            throw;
                        }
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
    }
}
