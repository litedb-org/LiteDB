using System.Reflection;
using LiteDB;
using LiteDB.Engine;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3292_StreamCloseCheckpoint;

/// <summary>
/// CHECKPOINT = 0 means no checkpoint at Dispose. A database over a caller's stream without a log stream keeps
/// its log in memory, so a clean Dispose silently lost every commit since the last checkpoint.
/// Fixed: such a database checkpoints when it closes, whatever the pragma says.
///
/// Exit code 0: the defect reproduced (the known-bad LiteDB must do this). Exit code 1: the fixed
/// behavior was verified in full (the candidate must do this). Exit code 2: anything else.
/// </summary>
internal static class Program
{
    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var engine = typeof(LiteDatabase).Assembly;
        host.SendLog($"LiteDB {engine.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion} loaded from {engine.Location}");
        // A development prerelease build (LITEDB_PREDEV) refuses to open files until this is acknowledged.
        engine.GetType("LiteDB.LiteDBPragmas")?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        try
        {
            var lost = 0;
            var cases = 0;
            foreach (var password in new[] { null, "secret" })
            foreach (var stored in new[] { false, true })
            {
                var count = Run(password, stored);
                if (count != 1 && count != 2) throw new InvalidOperationException($"{count} documents instead of 1 or 2");
                host.SendLog($"encrypted: {password != null}, pragma already in the file: {stored}: {count} of 2 documents after a clean Dispose");
                cases++;
                if (count == 1) lost++;
            }
            if (lost != 0 && lost != cases) throw new InvalidOperationException($"only {lost} of {cases} cases lost a commit");
            host.SendResult(lost > 0, lost > 0
                ? $"REPRODUCED: a clean Dispose lost the commits since the last checkpoint ({lost} of {cases} databases)"
                : $"FIXED: a clean Dispose kept the commits since the last checkpoint ({cases} databases)");
            return lost > 0 ? 0 : 1;
        }
        catch (Exception error)
        {
            host.SendResult(false, $"INCONCLUSIVE: {error.GetType().Name}: {error.Message}", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 2;
        }
    }

    private static int Run(string? password, bool stored)
    {
        using var stream = new MemoryStream();
        using (var db = Open(stream, password))
        {
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            if (stored) db.CheckpointSize = 0;
            db.Checkpoint();
        }
        using (var db = Open(stream, password))
        {
            db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
        }
        using (var db = Open(stream, password)) return db.GetCollection("rows").Count();
    }

    private static LiteDatabase Open(Stream stream, string? password) =>
        new(new LiteEngine(new EngineSettings { DataStream = stream, Password = password }));
}
