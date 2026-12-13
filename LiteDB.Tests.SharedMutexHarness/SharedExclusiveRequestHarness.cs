using System.Diagnostics;
using LiteDB;
using LiteDB.Client.Shared;

/// <summary>
/// An exclusive requester for the Shared linger handoff tests (design v2.3 section 7), driven line
/// by line over stdin. Every command answers with exactly one line:
/// <c>&lt;command&gt;:ok:&lt;ms&gt;:&lt;outcome&gt;:&lt;increments&gt;:&lt;tail ms&gt;</c> or
/// <c>&lt;command&gt;:refused:&lt;ms&gt;:&lt;outcome&gt;:&lt;increments&gt;:&lt;exception type&gt;:&lt;message&gt;</c>,
/// where outcome is how the exclusive request ended ("none" when the operation was never refused).
/// A held request stage answers "at:&lt;stage&gt;" first and waits for one line.
/// </summary>
internal static class SharedExclusiveRequestHarness
{
    internal static bool TryRun(string mode, string filename, string[] args)
    {
        if (mode != "one-file-exclusive") return false;
        var password = args[3] == "-" ? null : args[3];
        LiteDatabase? db = null;
        var holds = new HashSet<string>();
        SharedExclusiveRequest.ExclusiveRequestStage = stage =>
        {
            lock (holds) if (!holds.Remove(stage)) return;
            Console.WriteLine("at:" + stage);
            Console.ReadLine();
        };
        string Run(string command, Func<LiteDatabase?> open)
        {
            SharedExclusiveRequest.LastOutcome = "none";
            SharedExclusiveRequest.LastIncrements = 0;
            SharedExclusiveRequest.LastTailMilliseconds = -1;
            var clock = Stopwatch.StartNew();
            try
            {
                var opened = open();
                if (opened != null) db = opened;
                return $"{command}:ok:{clock.ElapsedMilliseconds}:{SharedExclusiveRequest.LastOutcome}:{SharedExclusiveRequest.LastIncrements}:{SharedExclusiveRequest.LastTailMilliseconds}";
            }
            catch (Exception error)
            {
                var message = error.Message.Replace('\r', ' ').Replace('\n', ' ');
                return $"{command}:refused:{clock.ElapsedMilliseconds}:{SharedExclusiveRequest.LastOutcome}:{SharedExclusiveRequest.LastIncrements}:{error.GetType().Name}:{message}";
            }
        }
        ConnectionString Shared(bool oneFile) => new ConnectionString
        {
            Filename = filename, Connection = ConnectionType.Shared, SharedOneFile = oneFile, SharedLinger = 0, Password = password
        };
        Console.WriteLine("ready");
        while (true)
        {
            var command = Console.ReadLine();
            if (command == null || command == "exit") break;
            if (command == "direct")
                Console.WriteLine(Run(command, () => new LiteDatabase(new ConnectionString { Filename = filename, Connection = ConnectionType.Direct, Password = password })));
            else if (command == "legacy")
                Console.WriteLine(Run(command, () => { var opened = new LiteDatabase(Shared(oneFile: false)); opened.GetCollection("docs").Count(); return opened; }));
            else if (command == "shared")
                Console.WriteLine(Run(command, () => { var opened = new LiteDatabase(Shared(oneFile: true)); opened.GetCollection("docs").Count(); return opened; }));
            else if (command == "rebuild")
                Console.WriteLine(Run(command, () =>
                {
                    using var opened = new LiteDatabase(Shared(oneFile: true));
                    opened.Rebuild();
                    return null;
                }));
            else if (command.StartsWith("write:", StringComparison.Ordinal))
            {
                // Grows the data file and the WAL, then truncates the WAL (a Direct checkpoint).
                var count = int.Parse(command.Substring(6));
                var docs = db!.GetCollection("bulk");
                for (var i = 0; i < count; i++) docs.Insert(new BsonDocument { ["payload"] = new string('d', 2000) });
                db.GetCollection("docs").Upsert(new BsonDocument { ["_id"] = 700, ["value"] = "direct" });
                db.Checkpoint();
                Console.WriteLine(command);
            }
            else if (command == "close")
            {
                db?.Dispose();
                db = null;
                Console.WriteLine("closed");
            }
            else if (command.StartsWith("tail:", StringComparison.Ordinal))
            {
                // The release tail the request retries through after the last idle peer left.
                SharedExclusiveRequest.ReleaseTail = TimeSpan.FromMilliseconds(int.Parse(command.Substring(5)));
                Console.WriteLine(command);
            }
            else if (command.StartsWith("hold:", StringComparison.Ordinal))
            {
                lock (holds) holds.Add(command.Substring(5));
                Console.WriteLine("holding");
            }
            else throw new Exception("Unknown command " + command);
        }
        db?.Dispose();
        Console.WriteLine("done");
        return true;
    }
}
