using System.Diagnostics;
using System.IO;
using LiteDB;
using LiteDB.Client.Shared;

/// <summary>
/// Child role for SharedMutexHandoff_Tests. Per round the test names a way to wait for the shared
/// mutex it holds; the child waits that way and prints the Stopwatch timestamp of the acquisition
/// (system-wide monotonic, so the test compares it with its own release timestamp):
///   wait   - the production cancellable turnstile wait (every blocking acquisition)
///   poll   - the same wait forced to poll
///   timed  - the production timed wait of the open path (SharedNamedMutexWait.WaitOne)
///   slice  - a blocking cancellable wait in 200 ms WaitOne slices (the control: on platforms whose
///            timed waits wake on release it is as fast as block, elsewhere it is visibly late)
///   block  - an untimed WaitOne(), the reference that wakes as soon as the lock is released
///   cpu-wait / cpu-poll / cpu-timed - as wait / poll / timed, and also print the process CPU time spent waiting
/// </summary>
internal static class MutexHandoffHarness
{
    internal static bool TryRun(string mode, string filename, string[] args)
    {
        if (mode != "mutex-handoff") return false;
        var rounds = int.Parse(args[4]);
        // The test passes a path (its cleanup handles paths); the mutex is named after the file name.
        var name = Path.GetFileName(filename);
        using var main = SharedMutexFactory.Create(name);
        using var turn = SharedMutexFactory.Create(name + ".Turn");
        var production = new SharedMutexTurnstile(turn);
        var polling = new SharedMutexTurnstile(turn) { Polls = true };
        var sliced = new SharedMutexTurnstile(turn) { Polls = false, Slice = TimeSpan.FromMilliseconds(200) };
        Console.WriteLine("ready");
        for (var round = 0; round < rounds; round++)
        {
            var command = Console.ReadLine();
            Console.WriteLine("waiting");
            var cpu = Process.GetCurrentProcess().TotalProcessorTime;
            var waited = Stopwatch.StartNew();
            switch (command)
            {
                case "wait": case "cpu-wait": production.WaitCancellable(main, () => false); break;
                case "poll": case "cpu-poll": polling.WaitCancellable(main, () => false); break;
                case "slice": sliced.WaitCancellable(main, () => false); break;
                case "timed": case "cpu-timed":
                    if (!SharedNamedMutexWait.WaitOne(main, TimeSpan.FromSeconds(30))) throw new TimeoutException("timed wait");
                    break;
                case "block": main.WaitOne(); break;
                default: throw new InvalidOperationException("unknown wait " + command);
            }
            var acquired = Stopwatch.GetTimestamp();
            var spent = Process.GetCurrentProcess().TotalProcessorTime - cpu;
            waited.Stop();
            main.ReleaseMutex();
            Console.WriteLine(command.StartsWith("cpu-", StringComparison.Ordinal)
                ? FormattableString.Invariant($"acquired {acquired} cpu {spent.TotalMilliseconds:0.000} wall {waited.Elapsed.TotalMilliseconds:0.000}")
                : "acquired " + acquired);
        }
        Console.WriteLine("done");
        return true;
    }
}
