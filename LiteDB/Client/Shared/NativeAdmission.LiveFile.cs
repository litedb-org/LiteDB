using System;
using System.IO;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    // The admitted file against the one now at the database path. Tools and users replace a database by renaming
    // another file over it, or delete it. The locks, and every open descriptor, stay with the old file then.
    internal sealed partial class NativeAdmission
    {
        /// <summary>
        /// The database path still names the admitted file, or the one <paramref name="key"/> names: one look at the
        /// path, no lock. The caller owns the Shared mutex or closes, so no replacement of its own is running.
        /// On macOS FAT and exFAT the admission is the directory's (D-33) and file IDs prove nothing.
        /// </summary>
        internal bool IsFileAtPath(string key = null)
        {
            var entry = _entry;
            return entry?.File == null || entry.Folder != null || DatabaseFileIdentity.At(entry.Path) == (key ?? entry.Key);
        }

        /// <summary>The key of the admitted file now: a rebuild, and legacy Shared (<see cref="FollowFile"/>), change it.</summary>
        internal string FileKey => _entry?.Key;

        /// <summary>
        /// The admission's own descriptor has the file at the path open. Reads both identities now: a rename can
        /// change the one of a FAT file. An unlocked entry (D-23) has no descriptor; there only a file must exist.
        /// </summary>
        internal bool HoldsFileAtPath()
        {
            var entry = _entry;
            if (entry?.File == null) return entry == null || System.IO.File.Exists(entry.Path);
            if (entry.Folder == null) return DatabaseFileIdentity.At(entry.Path) == entry.File.CurrentIdentity;
            try
            {
                using var live = new DatabaseFileLock(entry.Path, true, false, admission: true);
                return live.SameDatabase(entry.File);
            }
            catch (FileNotFoundException) { return false; }
        }

        internal IOException FileReplaced(string mode = "Shared") => new IOException("The database file '" + _entry?.Path + "' was replaced, moved or deleted " +
            "while a " + mode + " connection had it open. " + (mode == "Direct" ? "It cannot be rebuilt. " :
            "Nothing more is written to the old file. ") + "Close every connection to this database, " +
            "then open it again; close them before you replace or delete the file.");

        /// <summary>
        /// Legacy Shared opens its files for every operation, so it goes on with the file that is now at the path, as
        /// 5.0.21 did. Its admission has to go there first: with the locks on the old file, a Direct connection to the new
        /// one would not know about it. Called with the Shared mutex held, before an engine opens.
        /// </summary>
        internal void FollowFile(EngineSettings settings)
        {
            this.EnsureValid();
            if (this.IsFileAtPath()) return;
            using var pathGate = EnterOpenPath(settings.Filename, settings.ReadOnly, create: true);
            using (UninterruptedLock.Enter(Gate))
            {
                try { Follow(_entry, settings, pathGate); }
                catch (AdmissionConflictException error) { throw RefusedByOther(error, null); }
                catch (LocalConflictException error) { throw RefusedByThisProcess(error); }
            }
        }

        // Under Gate: a legacy Shared open takes the process's older connections to the new file, which they would
        // follow at their next operation, instead of being refused beside them.
        private static void FollowOldEntry(EngineSettings settings, PathFence pathGate, bool create)
        {
            var old = FindByPath(settings.Filename, null);
            if (old == null || !old.Shared || old.OneFile || old.Faulted) return;
            if ((create && !settings.ReadOnly) || File.Exists(settings.Filename)) Follow(old, settings, pathGate);
        }

        // Under Gate. A failure leaves the entry on the old file.
        private static void Follow(Entry entry, EngineSettings settings, PathFence pathGate)
        {
            if (DatabaseFileIdentity.At(entry.Path) == entry.Key) return;
            RebuildRecovery.EnsureAvailable(settings);
            DatabaseFileLock file = null;
            try
            {
                // The entry's descriptor serves every connection of this process (NeedsWritableLock).
                try { file = new DatabaseFileLock(entry.Path, entry.File.ReadOnly, false, entry.Path, readOnlyFallback: entry.File.LocksDataFile, admission: true); }
                catch (FileNotFoundException) when (!settings.ReadOnly)
                {
                    if (!pathGate.FencesCreation) throw PathBusy();
                    file = new DatabaseFileLock(entry.Path, false, true, entry.Path, admission: true);
                }
                var key = KeyOf(file);
                if (Entries.ContainsKey(key)) throw new LocalConflictException(Alias);
                MoveLocks(entry, file);
                file = null;
                Entries.Remove(entry.Key);
                entry.Key = key;
                Entries.Add(key, entry);
                _replacements++;
            }
            finally { file?.Dispose(); }
        }

        /// <summary>
        /// Under Gate, for a file that no entry holds (<paramref name="key"/> null: it is about to be created). Refuse
        /// while this process still has the file open that was at this path before: two owners would share the path's
        /// WAL, and either can empty or delete it under the other.
        /// </summary>
        private static void RequireNoOldFile(string path, string key)
        {
            var old = FindByPath(path, key);
            if (old == null) return;
            if (old.Replacing) throw PathBusy(); // a rebuild of this process: the new file is about to get the entry
            if (old.Faulted) throw new LocalConflictException("Native replacement failed. Close all local connections before reopening.");
            throw new LocalConflictException("The file at this path was replaced, moved or deleted while it was open: first close the " +
                "connections that still use the old file. Two databases must not write to one log file.")
                // A participant that only lingers on the old file is released, and the open tried again (OpenAfterMove).
                { PreviousPath = old.OneFile ? old.Path : null };
        }

        // Under Gate: the entry of this path that holds another file than the key names. Not one on macOS FAT or
        // exFAT, which is found by its path anyway (RequireOwnPath), nor an unlocked one, which has no identity.
        private static Entry FindByPath(string path, string key)
        {
            foreach (var entry in Entries.Values)
                if (entry.File != null && entry.Folder == null && entry.Key != key && string.Equals(entry.Path, path,
                    DatabaseFileIdentity.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return entry;
            return null;
        }
    }
}
