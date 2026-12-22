using LiteDB;

internal static class DirectHostHarness
{
    internal static bool TryRun(string mode, string filename, string password)
    {
        if (!mode.StartsWith("direct-host-", StringComparison.Ordinal)) return false;
        if (mode == "direct-host-durable-liveness")
        {
            DirectHostLivenessHarness.Run(filename, password);
            return true;
        }
        if (mode == "direct-host-shared-admission-hold")
        {
            using var database = new LiteDatabase(new ConnectionString
                { Filename = filename, Password = password, Connection = ConnectionType.Shared, SharedOneFile = false });
            database.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "child" });
            database.GetCollection("docs").EnsureIndex("value");
            Console.WriteLine("ready");
            Console.ReadLine();
            Console.WriteLine("done");
            return true;
        }
        if (mode == "direct-host-hold")
        {
            using var database = new LiteDatabase(new ConnectionString { Filename = filename, Password = password });
            database.CheckpointSize = 0;
            database.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "acknowledged" });
            database.GetCollection("docs").EnsureIndex("value");
            database.BeginTrans();
            database.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
            Console.WriteLine("ready");
            Console.ReadLine();
            database.Rollback();
            Console.WriteLine("done");
            return true;
        }
        if (mode == "direct-host-create-race")
        {
            // Two of these start on one missing database; "go" releases them together. Each creates or opens it as
            // a writer and reports whether it was admitted; at most one may be. Binary collation: a process with
            // invariant globalization can open what the other created.
            Console.WriteLine("waiting");
            Console.ReadLine();
            try
            {
                using var database = new LiteDatabase(new ConnectionString { Filename = filename, Password = password, Collation = Collation.Binary });
                database.GetCollection("docs").Insert(new BsonDocument { ["_id"] = Environment.ProcessId });
                Console.WriteLine("admitted");
                Console.ReadLine();
            }
            catch (IOException error) when (RefusedByAnotherProcess(error))
            {
                Console.WriteLine("refused");
                Console.ReadLine();
            }
            Console.WriteLine("done");
            return true;
        }
        if (mode == "direct-host-readonly-hold")
        {
            // AS2-XPROC-1: a live read-only Direct reader that must keep one consistent view.
            using var database = new LiteDatabase(new ConnectionString { Filename = filename, Password = password, ReadOnly = true });
            Console.WriteLine("ready " + database.GetCollection("docs").Count());
            Console.ReadLine();
            Console.WriteLine("after " + database.GetCollection("docs").Count());
            Console.WriteLine("done");
            return true;
        }
        if (mode == "direct-host-rebuild-refused")
        {
            foreach (var connection in new[] { ConnectionType.Direct, ConnectionType.Shared })
            {
                try
                {
                    using var database = new LiteDatabase(new ConnectionString { Filename = filename, Password = password, Connection = connection, SharedOneFile = false });
                    throw new InvalidOperationException("Incomplete rebuild unexpectedly opened");
                }
                catch (LiteException error) when (error.ErrorCode == LiteException.REBUILD_INCOMPLETE) { }
            }
            Console.WriteLine("done");
            return true;
        }
        if (mode == "direct-host-storage-refused" || mode == "direct-host-unsafe-open")
        {
            // D-23: the default refuses storage that cannot hold native admission; the opt-in opens it.
            var optIn = mode == "direct-host-unsafe-open";
            try
            {
                using var database = new LiteDatabase(new ConnectionString { Filename = filename, Password = password,
                    Admission = optIn ? AdmissionMode.UnsafeSharedStorage : AdmissionMode.Native });
                database.GetCollection("docs").FindAll().ToArray();
                if (!optIn) throw new InvalidOperationException("Storage refusal unexpectedly opened");
            }
            catch (IOException error) when (!optIn && error.Message.Contains("Admission=unsafe-shared-storage", StringComparison.Ordinal)) { }
            Console.WriteLine("done");
            return true;
        }
        var shared = mode == "direct-host-shared-refused" || mode == "direct-host-readonly-shared-refused";
        var refused = mode.EndsWith("refused", StringComparison.Ordinal);
        try
        {
            using var database = new LiteDatabase(new ConnectionString { Filename = filename, Password = password,
                SharedOneFile = false, Connection = shared ? ConnectionType.Shared : ConnectionType.Direct,
                ReadOnly = mode.Contains("readonly", StringComparison.Ordinal) });
            database.GetCollection("docs").FindAll().ToArray();
            if (refused) throw new InvalidOperationException("Conflicting open unexpectedly succeeded");
        }
        catch (IOException error) when (refused)
        {
            // The conflict itself, not any error on the admission path (every stack trace names NativeAdmission).
            if (!RefusedByAnotherProcess(error)) throw;
        }
        Console.WriteLine("done");
        return true;
    }

    // A lock another process holds: the admission refusal ("another process holds ...") or the refused lock itself
    // ("another opener holds an incompatible lock").
    private static bool RefusedByAnotherProcess(Exception error)
    {
        for (var current = error; current != null; current = current.InnerException)
            if (current.Message.Contains("another process holds", StringComparison.Ordinal) ||
                current.Message.Contains("another opener holds an incompatible lock", StringComparison.Ordinal)) return true;
        return false;
    }
}
