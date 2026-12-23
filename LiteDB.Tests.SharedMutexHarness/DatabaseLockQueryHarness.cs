using LiteDB.Client.Shared;

// Asks from a process of its own, which takes no lock, which native locks of a database are held.
// One line of 0 and 1 per line of input, any other input ends it.
internal static class DatabaseLockQueryHarness
{
    internal static bool TryRun(string mode, string filename)
    {
        if (mode != "lock-query") return false;
        using var file = new DatabaseFileLock(filename, readOnly: false, create: false, admission: true);
        Console.WriteLine(file.FolderKeyed ? "folder" : "ready");
        while (Console.ReadLine() == "query")
        {
            var held = new[]
            {
                file.Conflicts(DatabaseFileLock.Admission), file.Conflicts(DatabaseFileLock.SharedParticipant),
                file.Conflicts(DatabaseFileLock.Family), file.Conflicts(DatabaseFileLock.MappedFamily),
                file.Conflicts(DatabasePathLock.DomainLength, DatabasePathLock.DomainLength),
                file.Conflicts(2 * DatabasePathLock.DomainLength, DatabasePathLock.DomainLength),
                file.Conflicts(3 * DatabasePathLock.DomainLength, DatabasePathLock.DomainLength),
                file.Conflicts(4 * DatabasePathLock.DomainLength, DatabasePathLock.DomainLength),
                file.Conflicts(DatabaseCoordinationLock.Start, DatabaseCoordinationLock.End - DatabaseCoordinationLock.Start)
            };
            Console.WriteLine(string.Concat(held.Select(x => x ? '1' : '0')));
        }
        return true;
    }
}
