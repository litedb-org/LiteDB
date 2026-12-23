using LiteDB;
using LiteDB.Engine;

// A default (one-file) writable Shared open converting a LiteDB 5.x data and log pair,
// paused at one crash point of the conversion so that the test can kill the process there.
internal static class SharedLegacyConversionHarness
{
    internal static bool TryRun(string mode, string filename, string? password, string[] args)
    {
        if (mode == "legacy-readonly-hold" || mode == "legacy-readonly-attach")
        {
            // A read-only one-file participant: streaming the replayed 5.x content, or only attached.
            using var reader = new SharedEngine(new EngineSettings { Filename = filename, Password = password, ReadOnly = true, LegacyIndexScan = true });
            if (reader.MappedReaderTable == null) throw new InvalidOperationException("The read-only default open did not select the one-file participant.");
            using var rows = reader.Query("rows", new Query());
            if (!rows.Read()) throw new InvalidOperationException("No legacy row.");
            if (mode == "legacy-readonly-attach") rows.Dispose();
            Console.WriteLine("ready");
            Console.ReadLine();
            Console.WriteLine("done");
            return true;
        }
        if (mode != "legacy-conversion-cut") return false;
        var stage = args[4];
        var reached = 0;
        EngineState.SimulateProcessCrash = phase =>
        {
            if (phase != stage || Interlocked.Exchange(ref reached, 1) != 0) return;
            Console.WriteLine("ready");
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        };
        // No SharedOneFile choice: the selection an application gets by default.
        using (var engine = new SharedEngine(new EngineSettings { Filename = filename, Password = password }))
        {
            if (engine.MappedReaderTable == null) throw new InvalidOperationException("The default open did not select the one-file participant.");
        }
        // The crash point was never reached: the test fails on this line instead of "ready".
        Console.WriteLine("completed without " + stage);
        return true;
    }
}
