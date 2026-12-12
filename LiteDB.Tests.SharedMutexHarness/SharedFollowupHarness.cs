using System.Reflection;
using LiteDB;
using LiteDB.Engine;

internal static class SharedFollowupHarness
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static bool TryRun(string mode, string filename, string? password)
    {
        if (!mode.StartsWith("followup-", StringComparison.Ordinal)) return false;
        using var engine = new SharedEngine(new EngineSettings { SharedOneFile = false, Filename = filename, Password = password });
        if (mode == "followup-generations")
        {
            var readers = new Dictionary<int, IBsonDataReader>();
            try
            {
                while (Console.ReadLine() is string command && command != "done")
                {
                    var parts = command.Split(':');
                    var revision = int.Parse(parts[1]);
                    if (parts[0] == "open") readers.Add(revision, engine.Query("docs", new Query()));
                    else
                    {
                        using var reader = readers[revision];
                        var id = 0;
                        while (reader.Read())
                        {
                            var doc = reader.Current;
                            var payload = new string((char)('a' + id % 26), 3000) + ":" + revision;
                            if (doc["_id"].AsInt32 != id || doc["value"].AsInt32 != revision || doc["payload"].AsString != payload)
                                throw new Exception("Changed snapshot " + revision + " at " + id);
                            id++;
                        }
                        if (id != 32) throw new Exception("Missing snapshot records");
                        readers.Remove(revision);
                    }
                    Console.WriteLine(command);
                }
            }
            finally { foreach (var reader in readers.Values) reader.Dispose(); }
        }
        else if (mode == "followup-wait")
        {
            var turn = typeof(SharedEngine).GetField("_turnstile", Private)!.GetValue(engine)!;
            var mutex = (Mutex)typeof(SharedEngine).GetField("_mutex", Private)!.GetValue(engine)!;
            turn.GetType().GetProperty("BeforeMainWait", Private)!.SetValue(turn, (Action)(() => Console.WriteLine("ready")));
            try { turn.GetType().GetMethod("Wait")!.Invoke(turn, new object?[] { mutex, null }); }
            catch (TargetInvocationException ex) when (ex.InnerException is AbandonedMutexException) { }
            mutex.ReleaseMutex();
        }
        else if (mode == "followup-owner")
        {
            engine.Insert("ack", new[] { new BsonDocument { ["_id"] = 1, ["value"] = 42 } }, BsonAutoId.Int32);
            var owner = typeof(SharedEngine).GetField("_owner", Private)!.GetValue(engine)!;
            owner.GetType().GetMethod("Enter")!.Invoke(owner, new object[] { true });
            Console.WriteLine("ready");
            Console.ReadLine();
            owner.GetType().GetMethod("Exit")!.Invoke(owner, new object[] { -1 });
        }
        else if (mode == "followup-split-hold")
        {
            engine.BeginTrans();
            engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32);
            Console.WriteLine("ready");
            Console.ReadLine();
            engine.Commit();
        }
        else if (mode == "followup-split-probe")
        {
            // While another process holds the database mutex: is this process's named mutex the same object?
            var mutex = (Mutex)typeof(SharedEngine).GetField("_mutex", Private)!.GetValue(engine)!;
            var split = mutex.WaitOne(0);
            if (split) mutex.ReleaseMutex();
            Console.WriteLine(split ? "split" : "shared");
        }
        else if (mode == "followup-split-write")
        {
            // Report reaching the contested acquisition, and (split mutex stores) finding the
            // holder's lock file held, so the parent never mistakes a slow start for exclusion.
            var turn = typeof(SharedEngine).GetField("_turnstile", Private)!.GetValue(engine)!;
            var waiting = 0;
            turn.GetType().GetProperty("BeforeMainWait", Private)!.SetValue(turn, (Action)(() =>
            {
                if (Interlocked.Exchange(ref waiting, 1) == 0) Console.WriteLine("waiting");
            }));
            var contended = 0;
            typeof(SharedEngine).Assembly.GetType("LiteDB.Client.Shared.SharedLockFile")!
                .GetField("Contended", BindingFlags.Static | BindingFlags.NonPublic)!
                .SetValue(null, (Action<string>)(_ =>
                {
                    if (Interlocked.Exchange(ref contended, 1) == 0) Console.WriteLine("contended");
                }));
            engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 3 } }, BsonAutoId.Int32);
        }
        else if (mode == "followup-pin")
        {
            typeof(SharedEngine).GetProperty("PinHoldLimit", Private)!.SetValue(engine, TimeSpan.FromMinutes(1));
            typeof(SharedEngine).GetProperty("PinIdleLimit", Private)!.SetValue(engine, TimeSpan.FromMinutes(1));
            using var reader = engine.Query("docs", new Query());
            engine.Insert("pin", new[] { new BsonDocument { ["_id"] = 1, ["value"] = 0 } }, BsonAutoId.Int32);
            Console.WriteLine("ready");
            for (var i = 1; ; i++)
                engine.Update("pin", new[] { new BsonDocument { ["_id"] = 1, ["value"] = i } });
        }
        else if (mode == "followup-verify-pin")
        {
            using var database = new LiteDatabase(engine, disposeOnClose: false);
            foreach (var name in new[] { "docs", "cold" })
            {
                var rows = database.GetCollection(name).FindAll().OrderBy(doc => doc["_id"].AsInt32).ToArray();
                if (rows.Length != (name == "docs" ? 84 : 64)) throw new Exception("Missing recovered " + name);
                for (var id = 0; id < 64; id++)
                    if (rows[id]["_id"].AsInt32 != id || rows[id]["value"].AsInt32 != 0 ||
                        rows[id]["payload"].AsString != new string('x', 3000))
                        throw new Exception("Changed seed document " + name + "/" + id);
                for (var i = 64; i < rows.Length; i++)
                    if (rows[i]["_id"].AsInt32 != i + 36 || rows[i].Count != 1)
                        throw new Exception("Changed acknowledged insert " + i);
            }
        }
        else throw new ArgumentException(mode);
        Console.WriteLine("done");
        return true;
    }
}
