using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using LiteDB.Engine;

namespace LiteDB.Client.Shared
{
    // Cold-path admission only. No operation or cursor retains a reference.
    internal sealed class NativeAdmission : System.Runtime.ConstrainedExecution.CriticalFinalizerObject, IDisposable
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

        /// <summary>
        /// Why this process cannot take native admission for <paramref name="filename"/> on this
        /// platform, or null. Checked before any native call: callers then open without admission (D-23).
        /// </summary>
        internal static string PlatformFailure(string filename)
        {
            if (!DatabaseFileIdentity.PlatformSupported)
                return "unsupported platform (" + RuntimeInformation.OSDescription + ", " + RuntimeInformation.ProcessArchitecture + ")";
#if DEBUG || TESTING
            if (DatabaseFileIdentity.UnsupportedPlatform?.Invoke(System.IO.Path.GetFullPath(filename)) == true) return "unsupported platform (test)";
#endif
            return null;
        }

        internal const string UnqualifiedStorage = "unqualified storage";

        // A legacy Shared file on an unsupported platform opens without native admission (D-23).
        internal static void NormalizeShared(EngineSettings settings)
        {
            if (!IsFile(settings)) return;
            settings.NativeAdmissionOff = PlatformFailure(settings.Filename);
            if (settings.NativeAdmissionOff == null) Normalize(settings);
        }

        // Unqualified storage keeps the legacy Shared protocol without native admission (D-23).
        internal static NativeAdmission OpenShared(EngineSettings settings)
        {
            if (!IsFile(settings) || settings.NativeAdmissionOff != null) return null;
            var admission = Open(settings, shared: true, allowUnqualified: true);
            if (admission == null) settings.NativeAdmissionOff = UnqualifiedStorage;
            else settings.NativeAdmitted = true;
            return admission;
        }

        /// <summary>
        /// Takes native admission. With <paramref name="allowUnqualified"/>, a volume that is not
        /// qualified for native admission returns null instead of refusing: the caller opens without
        /// native admission, as dev and 5.x did (D-23). Without it such a volume is refused, and a
        /// file that does not exist yet is not created.
        /// </summary>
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
            Entry upgraded = null;
            try
            {
                lock (Gate)
                {
                    using var identity = new DatabaseFileLock(settings.Filename, true, false);
                    if (!Entries.TryGetValue(identity.Identity, out var entry))
                        return new Replacement(path, null, null);
                    if (entry.Shared)
                    {
                        if (DatabaseFileIdentity.Windows) entry.File.Unlock(DatabaseFileLock.Admission);
                        try { entry.File.Lock(DatabaseFileLock.Admission, true); }
                        catch
                        {
                            if (DatabaseFileIdentity.Windows) entry.File.Lock(DatabaseFileLock.Admission, false);
                            throw;
                        }
                    }
                    if (entry.Shared) upgraded = entry;
                    replacement = new DatabaseFileLock(candidate, false, false);
                    replacement.Lock(DatabaseFileLock.Admission, true);
                    var result = new Replacement(path, entry, replacement);
                    replacement = null;
                    upgraded = null;
                    return result;
                }
            }
            catch
            {
                try
                {
                    replacement?.Dispose();
                    upgraded?.File.Downgrade(DatabaseFileLock.Admission);
                }
                finally { path.Dispose(); }
                throw;
            }
        }

        internal sealed class Replacement : IDisposable
        {
            private readonly IDisposable _path;
            private readonly Entry _entry;
            private readonly DatabaseFileLock _replacement;
            internal Exception PrimaryFailure;
            internal bool Published;
            internal Replacement(IDisposable path, Entry entry, DatabaseFileLock replacement)
            { _path = path; _entry = entry; _replacement = replacement; }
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
                                    DatabasePathLock.Claim(_replacement, _entry.Path);
                                    _replacement.Downgrade(DatabaseFileLock.Admission);
                                }
                                return;
                            }
                        }
                        _replacement.Dispose();
                        if (_entry.Shared) _entry.File.Downgrade(DatabaseFileLock.Admission);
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
