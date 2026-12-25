using LiteDB;
using LiteDB.Client.Shared;
using LiteDB.Engine;

/// <summary>
/// A second process for the Shared linger tests, driven line by line over stdin. Every
/// command answers with exactly one line, so the parent waits on named progress and
/// never on time. Arguments: linger milliseconds, then an optional password, then "nd" for
/// DurableCommits = false (Q2: the peer may park next to its synced WAL).
/// </summary>
internal static class SharedOneFileLingerHarness
{
    internal static bool TryRun(string mode, string filename, string[] args)
    {
        if (mode != "one-file-linger-peer") return false;
        var connection = new ConnectionString
        {
            Filename = filename, Connection = ConnectionType.Shared, SharedOneFile = true,
            SharedLinger = int.Parse(args[4]), Password = args[3] == "-" ? null : args[3],
            DurableCommits = !(args.Length > 5 && args[5] == "nd")
        };
        LiteDatabase? db = null;
        IBsonDataReader? lease = null;
        var seen = new List<string>();
        var holds = new HashSet<string>();
        // A held stage answers once, "at:<stage>" on the thread that reached it and waits for one line.
        void At(string kind, string stage)
        {
            lock (seen) seen.Add(kind + ":" + stage);
            lock (holds) if (!holds.Remove(kind + ":" + stage)) return;
            Console.WriteLine("at:" + stage);
            Console.ReadLine();
        }
        SharedMemoryFinalClose.FinalCloseStage = stage => At("final", stage);
        EngineState.SimulateProcessCrash = stage => At("crash", stage);
        SharedEngine.IdleCheckpointStage = stage => At("idle", stage); // S2
        SharedLogSweep.SweepStage = stage => At("sweep", stage); // S2
        // S3b: this process's idle participants handed to the drain worker.
        // S4: "freeze" stops this process's ticker at its next evaluation until "thaw" (an idle
        // process that never ticks, design 7.7).
        var thawed = new ManualResetEventSlim(true);
        SharedIdleTicker.TickerStage = (stage, _) =>
        {
            if (stage == "evaluate") thawed.Wait();
            if (stage == "queued") At("ticker", stage);
        };
        // S3b: a participant keeps its number for its lifetime, so equal numbers mean it was reused.
        var participants = new System.Runtime.CompilerServices.ConditionalWeakTable<SharedMemoryReaderTable, object>();
        var numbered = 0;
        // S7: a connection object keeps its number for its lifetime, so equal numbers mean it was adopted.
        var engines = new System.Runtime.CompilerServices.ConditionalWeakTable<SharedEngine, object>();
        var numberedEngines = 0;
        Console.WriteLine("ready");
        while (true)
        {
            var command = Console.ReadLine();
            if (command == null || command == "exit") break;
            if (command == "open" || command == "open:ro")
            {
                connection.ReadOnly = command == "open:ro";
                db = new LiteDatabase(connection);
                // The close finds the tenure of the last write, however long the next command takes.
                LiteDB.Tests.DatabaseEngine.Shared(db).PinIdleLimit = TimeSpan.FromMinutes(5);
                Console.WriteLine("opened");
            }
            else if (command.StartsWith("write:", StringComparison.Ordinal))
            {
                db!.GetCollection("docs").Upsert(new BsonDocument { ["_id"] = int.Parse(command.Substring(6)), ["value"] = "peer" });
                Console.WriteLine(command);
            }
            else if (command == "begin")
            {
                db!.BeginTrans();
                db.GetCollection("docs").Upsert(new BsonDocument { ["_id"] = 900, ["value"] = "uncommitted" });
                Console.WriteLine("begun");
            }
            else if (command == "rollback")
            {
                db!.Rollback();
                Console.WriteLine("rolled-back");
            }
            else if (command == "read")
            {
                Console.WriteLine("read:" + db!.GetCollection("docs").Count());
            }
            else if (command.StartsWith("hold:", StringComparison.Ordinal))
            {
                lock (holds) holds.Add(command.Substring(5));
                Console.WriteLine("holding");
            }
            else if (command == "close")
            {
                // The hold, if any, answers "at:<stage>" first and continues on the next line.
                db!.Dispose();
                db = null;
                var log = new FileInfo(FileHelper.GetLogFile(filename));
                Console.WriteLine("closed:" + (log.Exists ? log.Length : 0));
            }
            else if (command == "release")
            {
                LiteDatabase.ReleaseAllIdle();
                Console.WriteLine("released");
            }
            else if (command == "lease")
            {
                // S3b: an open streaming result (more rows than a buffered one; the test seeds them in
                // "bulk") holds a reader lease at the current version until "unlease".
                lease = db!.Execute("SELECT $ FROM bulk");
                if (!lease.Read()) throw new Exception("No row to lease");
                Console.WriteLine(command);
            }
            else if (command == "unlease")
            {
                lease!.Dispose();
                lease = null;
                Console.WriteLine(command);
            }
            else if (command == "participant")
            {
                var engine = LiteDB.Tests.DatabaseEngine.Shared(db);
                var number = participants.GetValue(engine.MappedReaderTable, _ => ++numbered);
                Console.WriteLine("participant:" + number);
            }
            else if (command == "engine")
            {
                var engine = LiteDB.Tests.DatabaseEngine.Shared(db);
                Console.WriteLine("engine:" + engines.GetValue(engine, _ => ++numberedEngines));
            }
            else if (command.StartsWith("handle:", StringComparison.Ordinal))
            {
                // S7: a phase 4 transaction handle writes one row and commits.
                using var transaction = db!.BeginTransaction();
                transaction.GetCollection("docs").Upsert(new BsonDocument { ["_id"] = int.Parse(command.Substring(7)), ["value"] = "handle" });
                transaction.Commit();
                Console.WriteLine(command);
            }
            else if (command == "freeze" || command == "thaw")
            {
                if (command == "freeze") thawed.Reset(); else thawed.Set();
                Console.WriteLine(command);
            }
            else if (command == "seen")
            {
                lock (seen) Console.WriteLine("seen:" + string.Join(",", seen));
            }
            else throw new Exception("Unknown command " + command);
        }
        db?.Dispose();
        Console.WriteLine("done");
        return true;
    }
}
