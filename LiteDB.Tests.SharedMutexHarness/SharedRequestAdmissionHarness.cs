using LiteDB;
using LiteDB.Client.Shared;

internal static class SharedRequestAdmissionHarness
{
    internal static bool TryRun(string mode, string filename, string[] args)
    {
        if (mode == "request-seed-hold")
        {
            using var seed = new LiteDatabase(new ConnectionString { Filename = filename, Connection = ConnectionType.Shared });
            seed.GetCollection("sentinel").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "untouched" });
            Console.WriteLine("ready");
            Console.ReadLine();
            return true;
        }
        if (mode == "request-dms-hold")
        {
            using var locks = new SharedRangeLocks(filename);
            if (!locks.TryExclusiveDms()) throw new Exception("DMS was already owned");
            Console.WriteLine("ready");
            Console.ReadLine();
            return true;
        }
        if (mode == "request-write-hold")
        {
            using var locks = new SharedRangeLocks(filename);
            locks.EnterWrite();
            Console.WriteLine("ready");
            Console.ReadLine();
            return true;
        }
        if (mode == "request-open-behind-close")
        {
            // Reports the bootstrap and shared DMS waits, then the outcome.
            SharedMemoryAuthority.BootstrapStage = stage =>
            {
                if (stage == "bootstrap-wait") Console.WriteLine("waiting");
                if (stage == "dms-share-wait") Console.WriteLine("sharing");
            };
            try
            {
                using var engine = new SharedEngine(new LiteDB.Engine.EngineSettings
                { Filename = filename, SharedOneFile = true, Password = args[3] == "-" ? null : args[3] });
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                Console.WriteLine("opened:" + db.GetCollection("docs").Count());
            }
            catch (IOException error) { Console.WriteLine("failed:" + error.Message); }
            finally { SharedMemoryAuthority.BootstrapStage = null; }
            return true;
        }
        if (mode != "request-open-loop") return false;
        var worker = int.Parse(args[4]);
        Console.WriteLine("ready");
        Console.ReadLine();
        Console.WriteLine("opening");
        for (var iteration = 0; iteration < 40; iteration++)
        {
            using var db = new LiteDatabase(new ConnectionString { Filename = filename, Connection = ConnectionType.Shared });
            var docs = db.GetCollection("requests");
            var id = worker * 1000 + iteration;
            docs.Insert(new BsonDocument { ["_id"] = id, ["value"] = "worker:" + worker });
            if (docs.FindById(id)["value"].AsString != "worker:" + worker) throw new Exception("Incorrect request read");
        }
        Console.WriteLine("done");
        return true;
    }
}
