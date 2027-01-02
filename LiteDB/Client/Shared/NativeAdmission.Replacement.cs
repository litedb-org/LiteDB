using System;
using System.IO;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    // A rebuild's replacement of the database file under its native admission.
    internal sealed partial class NativeAdmission
    {
        // The first opener's descriptor holds the locks of this process until the last one closes, also after
        // the first one did (Shared linger). Linux and macOS grant an exclusive lock only through a descriptor
        // open for writing (EBADF), and Rebuild and the offline upgrades convert the admission to exclusive.
        // So a writable connection never joins on a read-only one's descriptor. (Windows needs no write access,
        // and a folder-keyed lock file is opened for writing where that is possible.)
        private static bool NeedsWritableLock(Entry entry, DatabaseFileLock file) =>
            !DatabaseFileIdentity.Windows && entry.Shared && entry.Folder == null && entry.File.ReadOnly && !file.ReadOnly;

        /// <summary>
        /// Under Gate: takes every shared lock of the entry on <paramref name="file"/> as well, another
        /// descriptor of the same file, and then closes the entry's own. There is no moment without a lock.
        /// A failure leaves the entry as it was, and <paramref name="file"/> to the caller.
        /// </summary>
        private static void MoveLocks(Entry entry, DatabaseFileLock file)
        {
            file.Admit(shared: true);
            DatabasePathLock.Claim(file, entry.Path);
            if (!entry.ProtectedReads) ClaimFamily(file, entry.OneFile);
            var point = entry.CoordinationUsers > 0 ? DatabaseCoordinationLock.Claim(file, entry.Coordination) : 0;
            var previous = entry.File;
            entry.File = file;
            if (entry.CoordinationUsers > 0)
            {
                entry.CoordinationPoint = point;
                entry.CoordinationFile = file;
            }
            previous.Dispose();
        }

        // Called before the recovery marker permits any rename. The path fence
        // fences openers across the missing-name interval, and both inodes are locked.
        internal static Replacement LockReplacement(EngineSettings settings, string candidate)
        {
            // D-23: a file open without native admission holds no lock to move, and its unlocked entry is
            // keyed by path, which the replacement keeps. Rebuild installs under the path fence, which an
            // unsupported platform cannot take.
            if (settings.NativeAdmissionOff != null)
                return new Replacement(DatabaseFileIdentity.SupportedFor(settings.Filename) ? EnterPath(settings.Filename) : null, null, null);
            var path = EnterPath(settings.Filename);
            DatabaseFileLock replacement = null;
            Entry upgraded = null, fenced = null;
            try
            {
                using (UninterruptedLock.Enter(Gate))
                {
                    // Storage that does not qualify holds no native entry: only path-keyed unlocked ones.
                    DatabaseFileLock probe;
                    try { probe = new DatabaseFileLock(settings.Filename, true, false, admission: true); }
                    catch (UnqualifiedStorageException) { return new Replacement(path, null, null); }
                    using var identity = probe;
                    if (!Entries.TryGetValue(KeyOf(identity), out var entry))
                    {
                        // Never install beside an entry of this path: its locks would stay with the old file.
                        if (FindByPath(settings.Filename, KeyOf(identity)) != null)
                            throw new IOException("The database file was replaced while this process had it open. Close all local connections before rebuilding.");
                        return new Replacement(path, null, null);
                    }
                    // Read-only Direct processes share admission (D-24): replacing the file under one
                    // leaves it on the old inode (AS2-XPROC-1). Windows converts it like a Shared one.
                    var readOnlyDirect = entry.ReadOnly;
                    if (entry.Shared || (readOnlyDirect && DatabaseFileIdentity.Windows))
                    {
                        if (!TryConvertExclusive(entry))
                            throw DatabaseFileLock.Busy("Database replacement requires all other processes closed: another process holds native database admission.");
                        upgraded = entry;
                    }
                    else if (readOnlyDirect)
                    {
                        ReadOnlyReplacementFence.Enter(LockOf(entry));
                        fenced = entry;
                    }
                    replacement = new DatabaseFileLock(candidate, false, false, admission: true);
                    // D-33: the candidate is in the database's directory, whose lock file the entry holds already.
                    if (!replacement.FolderKeyed) replacement.Lock(DatabaseFileLock.Admission, true);
                    var result = new Replacement(path, entry, replacement, upgraded != null, fenced != null);
                    replacement = null;
                    upgraded = null;
                    fenced = null;
                    entry.Replacing = true;
                    return result;
                }
            }
            catch
            {
                try
                {
                    replacement?.Dispose();
                    upgraded?.File.Downgrade(DatabaseFileLock.Admission);
                    if (fenced != null) ReadOnlyReplacementFence.Exit(LockOf(fenced));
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
            // The old admission was converted to exclusive (Shared, or read-only Direct on
            // Windows), or fenced with the Shared-participant byte (read-only Direct on Unix).
            private readonly bool _converted, _fenced;
            internal Exception PrimaryFailure;
            internal bool Published;
            // The replacement is at the live path: installed, or left there by the rollback of a failed installation.
            private bool Installed => Published ||
                PrimaryFailure?.Data[RebuildService.LiveStateDataKey] as string == RebuildService.LiveStateReplacement;
            internal Replacement(IDisposable path, Entry entry, DatabaseFileLock replacement, bool converted = false, bool fenced = false)
            { _path = path; _entry = entry; _replacement = replacement; _converted = converted; _fenced = fenced; }
            public void Dispose()
            {
                try
                {
                    if (_entry == null) return;
                    using (UninterruptedLock.Enter(Gate))
                    {
                        _entry.Replacing = false;
                        _replacements++;
                        if (_entry.Folder != null)
                        {
                            // D-33: the directory's lock file keeps every lock and the key (the path); a published
                            // replacement only moves the data descriptor.
                            if (this.Installed) _entry.File.AdoptData(_replacement);
                            else _replacement.Dispose();
                            if (_converted) LockOf(_entry).Downgrade(DatabaseFileLock.Admission);
                            if (_fenced) ReadOnlyReplacementFence.Exit(LockOf(_entry));
                            return;
                        }
                        if (FileHelper.ExistsOrThrow(_entry.Path))
                        {
                            using var live = new DatabaseFileLock(_entry.Path, true, false, admission: true);
                            // A file ID that a rename can change (Linux vfat) cannot prove the installed name; a
                            // published replacement is at the live path, and its identity there keys the entry.
                            // The restored original can have the file ID there that the replacement had before.
                            if (this.Installed && (live.Identity == _replacement.Identity || live.Volume?.UnstableIdentity == true))
                            {
#if DEBUG || TESTING
                                ReplacementStage?.Invoke(_entry.Path, "before-rekey");
#endif
                                Entries.Remove(_entry.Key);
#if DEBUG || TESTING
                                ReplacementStage?.Invoke(_entry.Path, "old-identity-removed");
#endif
                                _entry.File.Dispose();
                                _entry.File = _replacement;
#if DEBUG || TESTING
                                ReplacementStage?.Invoke(_entry.Path, "replacement-assigned");
#endif
                                _entry.Key = live.Identity;
                                Entries.Add(_entry.Key, _entry);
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
                                else if (_entry.ReadOnly)
                                {
                                    // A read-only open that upgraded or repaired the file: its locks stay those of a
                                    // reader, so other read-only processes are admitted again (D-24).
                                    _replacement.Lock(DatabaseFileLock.ReadOnlyDirect, false);
                                    _replacement.Downgrade(DatabaseFileLock.Admission);
                                }
                                return;
                            }
                            // The original went to its backup name and back: that can change the file ID on FAT.
                            if (!this.Installed && live.Identity != _entry.Key && live.Identity == _entry.File.CurrentIdentity)
                            {
                                Entries.Remove(_entry.Key);
                                _entry.Key = live.Identity;
                                Entries.Add(_entry.Key, _entry);
                            }
                        }
                        _replacement.Dispose();
                        if (_converted) _entry.File.Downgrade(DatabaseFileLock.Admission);
                        if (_fenced) ReadOnlyReplacementFence.Exit(_entry.File);
                        // The file now at the path is not the one this process locked: nothing may run on it.
                        if (this.Installed) throw new IOException("The rebuilt database file changed while it was installed. Close all local connections before reopening.");
                    }
                }
                catch (Exception error)
                {
                    if (_entry != null)
                    {
                        _entry.Faulted = true;
                        if (_entry.File != _replacement) _entry.Stranded = _replacement;
                    }
                    if (PrimaryFailure != null)
                    {
                        var previous = PrimaryFailure.Data[RebuildService.RollbackErrorsDataKey] as AggregateException;
                        PrimaryFailure.Replace(RebuildService.RollbackErrorsDataKey, previous == null
                            ? new AggregateException(error) : new AggregateException(previous, error));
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
