using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3198_NestedOrAndOverflow;

/// <summary>
/// A child process runs the filter, because a stack overflow cannot be caught. The known-bad engine ends the
/// child with one (exit 0). The fix counts two rows (exit 10, required by repro.json). Anything else exits 2.
/// </summary>
internal static class Program
{
    private const string Child = "--child";
    private const string Counted = "COUNT=";
    private const string Filter = "(a = 1 OR LENGTH(b) = 2) AND (c = 1 OR false)";

    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == Child) return RunFilter();

        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var directory = Path.Combine(Path.GetTempPath(), "lr3198-" + Guid.NewGuid().ToString("N"));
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
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add(Child);
        // The crash is expected on the known-bad engine: no .NET dump, and a core file of the system goes
        // to a directory that is deleted afterwards.
        start.WorkingDirectory = directory;
        start.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The child did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            return "UNEXPECTED: the child did not end within 60 seconds";
        }

        var counted = output.GetAwaiter().GetResult().Trim();
        var crash = error.GetAwaiter().GetResult();
        if (process.ExitCode == 0 && counted == Counted + "2") return "FIXED: the filter returned 2 rows";
        if (process.ExitCode != 0 && counted.Length == 0 && crash.Contains("Stack overflow", StringComparison.OrdinalIgnoreCase))
        {
            return $"REPRODUCED: the filter ended its process with a stack overflow (exit code {process.ExitCode})";
        }

        return $"UNEXPECTED: exit code {process.ExitCode}, output '{counted}', error '{crash[..Math.Min(crash.Length, 500)]}'";
    }

    private static int RunFilter()
    {
        // A development prerelease build refuses to open files until this is acknowledged.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);
        using var db = new LiteDatabase(":memory:");
        var rows = db.GetCollection("c");
        rows.Insert(new BsonDocument { ["_id"] = 1, ["a"] = 1, ["b"] = "xy", ["c"] = 1 });
        rows.Insert(new BsonDocument { ["_id"] = 2, ["a"] = 5, ["b"] = "xy", ["c"] = 1 });
        rows.Insert(new BsonDocument { ["_id"] = 3, ["a"] = 5, ["b"] = "x", ["c"] = 1 });
        Console.WriteLine(Counted + rows.Count(Filter));
        return 0;
    }
}
