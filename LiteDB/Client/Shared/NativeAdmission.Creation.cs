using System.Collections.Generic;

namespace LiteDB.Client.Shared
{
    // D-32(b): admissions this process took on a database it found empty on macOS FAT or exFAT (DatabaseCreationGate).
    internal sealed partial class NativeAdmission
    {
        /// <summary>
        /// D-32(b): after an engine opened its database. An admission this process took on a database it found empty
        /// on macOS FAT or exFAT moves to the real file ID once the database has data (<see cref="DatabaseFileLock.Settle"/>).
        /// </summary>
        internal static void SettleCreated()
        {
            if (!DatabaseCreationGate.Any) return;
            lock (Gate) Settle();
        }

        // Entries by the provisional ID they were created with (Settle); live only while the entry is registered.
        private static readonly Dictionary<string, Entry> Provisional = new Dictionary<string, Entry>();

        // Called with Gate held, before every lookup by file ID.
        private static void Settle()
        {
            if (!DatabaseCreationGate.Any) return;
            List<Entry> moved = null;
            foreach (var entry in Entries.Values)
            {
                if (entry.File == null || !entry.File.Provisional || !entry.File.Settle() || entry.Key == entry.File.Identity) continue;
                (moved ?? (moved = new List<Entry>())).Add(entry);
            }
            if (moved == null) return;
            foreach (var entry in moved)
            {
                // A Shared participant may still name the database by the ID its admission had (BindCoordination).
                Provisional[entry.Key] = entry;
                Entries.Remove(entry.Key);
                entry.Key = entry.File.Identity;
                Entries.Add(entry.Key, entry);
            }
        }
    }
}
