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
        if (mode == "direct-host-grow-hold")
        {
            // A writer whose database keeps growing after its creation (macOS 15 FAT32 can change a file's ID then).
            using var database = new LiteDatabase(new ConnectionString { Filename = filename, Password = password });
            var docs = database.GetCollection("docs");
            for (var round = 0; round < 4; round++)
            {
                docs.InsertBulk(Enumerable.Range(round * 500, 500).Select(i => new BsonDocument { ["_id"] = i, ["pad"] = new string('x', 2000) }));
                database.Checkpoint();
            }
            Console.WriteLine("ready");
            Console.ReadLine();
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
#if TESTING
        if (mode == "direct-host-handoff")
        {
            // Reads the database, then closes it while another thread opens it for writing (DirectHandoff).
            var next = new ConnectionString { Filename = filename, Password = password };
            var reader = new LiteDatabase(new ConnectionString { Filename = filename, Password = password, ReadOnly = true });
            Console.WriteLine("reading " + reader.GetCollection("docs").Count());
            Console.ReadLine();
            try
            {
                using var writer = LiteDB.Tests.DirectHandoff.Open(next, reader.Dispose);
                Console.WriteLine("writing");
                Console.ReadLine();
                for (var id = 1000; id < 1050; id++) writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = id });
                Console.WriteLine("acknowledged 50");
                Console.ReadLine();
            }
            catch (IOException error) when (RefusedByAnotherProcess(error)) { Console.WriteLine("refused"); }
            Console.WriteLine("done");
            return true;
        }
#endif
        if (mode == "direct-host-container-account")
        {
            // .github/scripts/direct-container-accounts.sh: this account has no directory for named mutexes.
            using (var database = new LiteDatabase(new ConnectionString { Filename = filename, Password = password }))
            {
                database.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                database.Checkpoint();
                database.Rebuild();
                database.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
            }
            using (var database = new LiteDatabase(new ConnectionString { Filename = filename, Password = password }))
                if (database.GetCollection("docs").Count() != 2) throw new InvalidOperationException("Direct lost a document");
            Console.WriteLine("direct ok");
            try
            {
                new LiteDatabase(new ConnectionString { Filename = filename, Password = password, Connection = ConnectionType.Shared }).Dispose();
                throw new InvalidOperationException("Shared opened: this account can create named mutexes, so the run proves nothing");
            }
            catch (IOException error) when (error.Message.Contains("XDG_RUNTIME_DIR", StringComparison.Ordinal)) { Console.WriteLine(error.Message); }
            Console.WriteLine("done");
            return true;
        }
        if (mode == "direct-host-rebuild-refused")
        {
            // The rebuild is held for as long as this process runs, so the opens wait for it in vain.
#if TESTING
            LiteDB.Client.Shared.NativeAdmission.PathTimeout = TimeSpan.FromMilliseconds(500);
#endif
            foreach (var connection in new[] { ConnectionType.Direct, ConnectionType.Shared })
            {
                try
                {
                    using var database = new LiteDatabase(new ConnectionString { Filename = filename, Password = password, Connection = connection, SharedOneFile = false });
                    throw new InvalidOperationException("A file that a rebuild is replacing unexpectedly opened");
                }
                catch (IOException error) when (error.Message == "Database admission is busy; retry opening.") { }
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
    // ("another opener holds an incompatible lock"). Never a wait that ran out, so a lock that is never released
    // cannot pass as a refusal. LITEDB_HARNESS_REFUSAL names the reason the refusal must give (MacFatAdmission_Tests:
    // the D-33 rule); with it, a "busy, retry opening" refusal does not count either.
    private static bool RefusedByAnotherProcess(Exception error)
    {
        var reason = Environment.GetEnvironmentVariable("LITEDB_HARNESS_REFUSAL");
        var strict = !string.IsNullOrEmpty(reason);
        bool conflict = false, named = !strict;
        for (var current = error; current != null; current = current.InnerException)
        {
            var message = current.Message;
            if (current is TimeoutException || message.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("timeout", StringComparison.OrdinalIgnoreCase)) return false;
            if (strict && (message.Contains("retry", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("busy", StringComparison.OrdinalIgnoreCase))) return false;
            conflict |= message.Contains("another process holds", StringComparison.Ordinal) ||
                message.Contains("another opener holds an incompatible lock", StringComparison.Ordinal);
            named |= strict && message.Contains(reason!, StringComparison.Ordinal);
        }
        return conflict && named;
    }
}
