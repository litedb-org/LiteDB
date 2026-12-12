using LiteDB;
using LiteDB.Client.Shared;
using LiteDB.Engine;

// A participant that another test process drives line by line: commit, checkpoint (reporting
// what the attempt did), hold and release a reader lease, and pause at one named stage.
// mvcc one-file-truncate <file> <password|-> [stage|attach:<bootstrap stage>|-] [on|off][:<drain ms>]
internal static class SharedOneFileTruncateHarness
{
    internal static bool TryRun(string mode, string filename, string[] args)
    {
        if (mode != "one-file-truncate") return false;
        var stage = args.Length > 4 ? args[4] : "-";
        var options = (args.Length > 5 ? args[5] : "on").Split(':');
        var armed = false;
        var outcomes = new List<string>();
        Action<string> pause = at =>
        {
            if (!armed || at != stage) return;
            Console.WriteLine("cut");
            Console.ReadLine();
        };
        var settings = new EngineSettings
        {
            Filename = filename, SharedOneFile = true, Password = args[3] == "-" ? null : args[3],
            SharedTruncateWithPeers = options[0] != "off",
            CheckpointStage = pause,
            CheckpointOutcome = outcome => { lock (outcomes) outcomes.Add(outcome); },
            CheckpointDrainMilliseconds = options.Length > 1 ? int.Parse(options[1]) : (int?)null
        };
        // Pause this process's own attach at one bootstrap stage (see SharedMemoryAuthority.Open).
        if (stage.StartsWith("attach:", StringComparison.Ordinal))
            SharedMemoryAuthority.BootstrapStage = at =>
            {
                if (at != stage.Substring(7)) return;
                SharedMemoryAuthority.BootstrapStage = null;
                Console.WriteLine("cut");
                Console.ReadLine();
            };
        using var engine = new SharedEngine(settings) { CoordinatedIdleLimit = TimeSpan.FromMinutes(1) };
        using var db = new LiteDatabase(engine, disposeOnClose: false);
        IBsonDataReader reader = null;
        // What a held snapshot must contain: row 1 as it was read when the snapshot was taken,
        // every other row as seeded (value 0) or as this harness's own "fill" last wrote it.
        var filled = new Dictionary<int, int>();
        Dictionary<int, int> held = null;
        Console.WriteLine("ready");
        string command;
        while ((command = Console.ReadLine()) != null && command != "exit")
        {
            SharedMemoryReaderTable.PublicationStage = pause;
            EngineState.SimulateProcessCrash = pause;
            try
            {
                var space = command.IndexOf(' ');
                var name = space < 0 ? command : command.Substring(0, space);
                var value = space < 0 ? 0 : int.Parse(command.Substring(space + 1));
                switch (name)
                {
                    case "pragma": db.CheckpointSize = value; Console.WriteLine("pragma-set"); break;
                    case "commit":
                        armed = true;
                        db.GetCollection("docs").Update(Row(1, value));
                        armed = false;
                        Console.WriteLine("committed");
                        break;
                    case "fill":
                        // Rewrites of other rows: WAL growth that never changes row 1.
                        for (var i = 0; i < value; i++) { db.GetCollection("docs").Update(Row(2 + i % 100, i + 1)); filled[2 + i % 100] = i + 1; }
                        Console.WriteLine("filled");
                        break;
                    case "checkpoint":
                        lock (outcomes) outcomes.Clear();
                        armed = true;
                        db.Checkpoint();
                        armed = false;
                        Console.WriteLine("checkpointed:" + Last(outcomes));
                        break;
                    case "outcomes":
                        lock (outcomes) { Console.WriteLine("outcomes:" + string.Join(",", outcomes)); outcomes.Clear(); }
                        break;
                    case "read":
                        Console.WriteLine("value:" + db.GetCollection("docs").FindById(1)["value"].AsInt32);
                        break;
                    case "hold":
                        reader = engine.Query("docs", new Query());
                        if (!reader.Read()) throw new Exception("Held reader found no row");
                        held = new Dictionary<int, int>(filled) { [1] = reader.Current["value"].AsInt32 };
                        var torn = Torn(reader.Current.AsDocument, held);
                        Console.WriteLine(torn == null ? "holding:" + held[1] : "holding:torn " + torn);
                        break;
                    case "release":
                        // Count and compare every row: a snapshot that read a page of a later
                        // version (or a torn one) after the WAL went still has 160 rows.
                        var count = 1;
                        string mismatch = null;
                        while (reader.Read()) { count++; if (mismatch == null) mismatch = Torn(reader.Current.AsDocument, held); }
                        reader.Dispose();
                        reader = null;
                        Console.WriteLine(mismatch == null ? "released:" + count : "released:torn " + mismatch);
                        break;
                    case "log":
                        Console.WriteLine("log:" + (settings.SharedLogIsEmpty() ? "empty" : "content"));
                        break;
                    default: throw new Exception("Unknown truncate command: " + command);
                }
            }
            finally { SharedMemoryReaderTable.PublicationStage = null; EngineState.SimulateProcessCrash = null; armed = false; }
        }
        reader?.Dispose();
        return true;
    }

    /// <summary>Null when the row is the one the held snapshot must show, else what differs.</summary>
    private static string Torn(BsonDocument row, Dictionary<int, int> held)
    {
        var id = row["_id"].AsInt32;
        var expected = held.TryGetValue(id, out var value) ? value : 0;
        if (row["value"].AsInt32 != expected) return $"_id {id} value {row["value"]} expected {expected}";
        if (row["payload"].AsString != new string('x', 1024)) return $"_id {id} payload changed";
        return null;
    }

    private static string Last(List<string> outcomes)
    {
        lock (outcomes) return outcomes.Count == 0 ? "none" : outcomes[outcomes.Count - 1];
    }

    private static BsonDocument Row(int id, int value) => new BsonDocument
        { ["_id"] = id, ["value"] = value, ["payload"] = new string('x', 1024) };
}
