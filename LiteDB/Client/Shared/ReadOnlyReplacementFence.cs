using System.IO;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// Replacement exclusion for a read-only Direct admission on Unix (AS2-XPROC-1). Read-only
    /// descriptors cannot take a write lock, so the admission cannot convert to exclusive. The
    /// replacement holds the Shared-participant byte (a read lock) instead: a new read-only Direct
    /// opener takes Admission and then probes that byte, and a new Shared opener probes the entry's
    /// read-only Direct marker, so both refuse. Then no other holder of Admission may remain. Each
    /// side publishes before it probes, so a racing opener and the replacement cannot both succeed.
    /// </summary>
    internal static class ReadOnlyReplacementFence
    {
        internal static void Enter(DatabaseFileLock file)
        {
            file.Lock(DatabaseFileLock.SharedParticipant, false);
            bool others;
            try { others = file.Conflicts(DatabaseFileLock.Admission); }
            catch
            {
                Exit(file);
                throw;
            }
            if (!others) return;
            Exit(file);
            throw new IOException("Database replacement requires all other processes closed: another read-only Direct process holds the database.");
        }

        internal static void Exit(DatabaseFileLock file) => file.Unlock(DatabaseFileLock.SharedParticipant);
    }
}
