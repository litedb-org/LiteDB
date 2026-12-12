using System.Diagnostics;
using System.IO;
using LiteDB;
using LiteDB.Client.Shared;

/// <summary>
/// Child role for SharedMutexHandoff_Tests: per round, a cancellable turnstile wait for the shared
/// mutex the test holds, then the Stopwatch timestamp of the acquisition (system-wide monotonic, so
/// the test compares it with its own release timestamp).
/// </summary>
internal static class MutexHandoffHarness
{
    internal static bool TryRun(string mode, string filename, string[] args)
    {
        if (mode != "mutex-handoff") return false;
        // The test passes a path (its cleanup handles paths); the mutex is named after the file name.
        var name = Path.GetFileName(filename);
        var rounds = int.Parse(args[4]);
        using var main = SharedMutexFactory.Create(name);
        using var turn = SharedMutexFactory.Create(name + ".Turn");
        var turnstile = new SharedMutexTurnstile(turn);
        Console.WriteLine("ready");
        for (var round = 0; round < rounds; round++)
        {
            if (Console.ReadLine() != "wait") throw new InvalidOperationException("expected wait");
            Console.WriteLine("waiting");
            turnstile.WaitCancellable(main, () => false);
            var acquired = Stopwatch.GetTimestamp();
            main.ReleaseMutex();
            Console.WriteLine("acquired " + acquired);
        }
        Console.WriteLine("done");
        return true;
    }
}
