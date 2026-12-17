using LiteDB;
using LiteDB.Client.Shared;
using LiteDB.Engine;

/// <summary>
/// Q1 (owner decision 2026-12-17): a writer whose fence only its opted-out commits set repairs it at
/// tenure end. This child commits with DurableCommits = false and stops at one cut of that repair
/// (args[4]) until the parent kills it.
/// </summary>
internal static class SharedOneFileOptOutHarness
{
    internal static bool TryRun(string mode, string filename, string[] args)
    {
        if (mode != "one-file-optout-repair") return false;
        var password = args[3] == "-" ? null : args[3];
        using var engine = new SharedEngine(new EngineSettings
            { Filename = filename, SharedOneFile = true, DurableCommits = false, Password = password })
            { CoordinatedIdleLimit = TimeSpan.FromMinutes(1) };
        using var db = new LiteDatabase(engine, disposeOnClose: false);
        db.CheckpointSize = 0;
        // Armed by the commit's opted-out fence: the repair is the next publication after it.
        var armed = false;
        Action<string> pause = stage =>
        {
            if (stage == "writer-opted-out") armed = true;
            if (!armed || stage != args[4]) return;
            Console.WriteLine("cut");
            Console.ReadLine();
        };
        SharedMemoryReaderTable.PublicationStage = pause;
        EngineState.SimulateProcessCrash = pause;
        db.GetCollection("docs").Update(new BsonDocument
            { ["_id"] = 1, ["value"] = 1, ["payload"] = new string('x', 1024) });
        Console.WriteLine("committed");
        // End the tenure if a pin still holds it: its ordinary close repairs the fence.
        var pin = engine.Pin;
        if (pin != null) { pin.RequestRelease(false); pin.WaitReleased(); }
        Console.WriteLine("released");
        Console.ReadLine();
        return true;
    }
}
