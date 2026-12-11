using LiteDB;
using LiteDB.Client.Shared;
using LiteDB.Engine;

// A participant that another test process drives line by line: commit, checkpoint (reporting
// what the attempt did), hold and release a reader lease, and pause at one named stage.
// mvcc one-file-truncate <file> <password|-> [stage|-] [on|off]
internal static class SharedOneFileTruncateHarness
{
    internal static bool TryRun(string mode, string filename, string[] args)
    {
        if (mode != "one-file-truncate") return false;
        var stage = args.Length > 4 ? args[4] : "-";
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
            SharedTruncateWithPeers = args.Length <= 5 || args[5] != "off",
            CheckpointStage = pause,
            CheckpointOutcome = outcome => { lock (outcomes) outcomes.Add(outcome); }
        };
        using var engine = new SharedEngine(settings) { CoordinatedIdleLimit = TimeSpan.FromMinutes(1) };
        using var db = new LiteDatabase(engine, disposeOnClose: false);
        IBsonDataReader reader = null;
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
                        for (var i = 0; i < value; i++) db.GetCollection("docs").Update(Row(2 + i % 100, i + 1));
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
                        Console.WriteLine("holding:" + reader.Current["value"].AsInt32);
                        break;
                    case "release":
                        var count = 1;
                        while (reader.Read()) count++;
                        reader.Dispose();
                        reader = null;
                        Console.WriteLine("released:" + count);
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

    private static string Last(List<string> outcomes)
    {
        lock (outcomes) return outcomes.Count == 0 ? "none" : outcomes[outcomes.Count - 1];
    }

    private static BsonDocument Row(int id, int value) => new BsonDocument
        { ["_id"] = id, ["value"] = value, ["payload"] = new string('x', 1024) };
}
