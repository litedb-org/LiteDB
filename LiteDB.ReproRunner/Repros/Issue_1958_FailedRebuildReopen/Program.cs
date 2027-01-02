using System;
using System.IO;
using System.Linq;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_1958_FailedRebuildReopen;

/// <summary>
/// A rebuild that cannot write its replacement fails. The known-bad engine stays closed after that: every call
/// on the same database reports a disposed engine, until the program opens it again (exit 0). The fix opens the
/// untouched original again (exit 10, required by repro.json). Any other outcome exits 2.
/// </summary>
internal static class Program
{
    private const int EngineDisposed = 137;
    private const int Rows = 50;

    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        // A development prerelease build refuses to open files until this is acknowledged.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);
        var context = ReproContext.FromEnvironment();
        var root = string.IsNullOrEmpty(context.SharedDatabaseRoot) ? Path.GetTempPath() : context.SharedDatabaseRoot;
        var directory = Path.Combine(root, "lr1958-" + Guid.NewGuid().ToString("N").Substring(0, 12));
        Directory.CreateDirectory(directory);

        try
        {
            var outcome = Reproduce(directory);
            Console.WriteLine(outcome);
            var reproduced = outcome.StartsWith("REPRODUCED", StringComparison.Ordinal);
            host.SendResult(reproduced, outcome);
            return reproduced ? 0 : outcome.StartsWith("FIXED", StringComparison.Ordinal) ? 10 : 2;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 2;
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static string Reproduce(string directory)
    {
        var path = Path.Combine(directory, "r.db");
        // The rebuild writes its replacement through this log. A directory in its place stands for a full disk.
        var obstacle = Path.Combine(directory, "r-temp-log.db");
        Exception? rebuildError = null, useError = null;
        var after = -1;

        using (var db = new LiteDatabase(path))
        {
            var rows = db.GetCollection("rows");
            for (var i = 1; i <= Rows; i++) rows.Insert(new BsonDocument { ["_id"] = i });
            db.Checkpoint();
            Directory.CreateDirectory(obstacle);

            try { db.Rebuild(); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { rebuildError = error; }
            if (rebuildError == null) return "INCONCLUSIVE: the rebuild did not fail";

            try
            {
                rows.Insert(new BsonDocument { ["_id"] = Rows + 1 });
                after = rows.Count();
                Directory.Delete(obstacle);
                db.Rebuild();
            }
            catch (Exception error) { useError = error; }
        }

        if (Directory.Exists(obstacle)) Directory.Delete(obstacle);
        int cold;
        using (var db = new LiteDatabase(path)) cold = db.GetCollection("rows").FindAll().Count();

        if (useError is LiteException { ErrorCode: EngineDisposed } && cold == Rows)
            return $"REPRODUCED: after \"{rebuildError.Message}\" the open database reports \"{useError.Message}\"; opened again it has all {cold} documents";
        if (useError == null && after == Rows + 1 && cold == Rows + 1)
            return $"FIXED: after \"{rebuildError.Message}\" the open database took an insert and a second rebuild; opened again it has {cold} documents";
        return $"UNEXPECTED: use: {useError?.ToString() ?? "ok"}, count {after}, opened again {cold}";
    }
}
