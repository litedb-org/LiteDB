using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace LiteDB.AotTestHost
{
    /// <summary>
    /// Runs the suite in a worker copy of this executable. An exception that escapes a thread a test created ends
    /// the process (the runtime offers no way to survive it), so the worker records which test was running and the
    /// exception, and the supervisor records that test as failed and starts a new worker after it. The run then
    /// completes and every other test still has an outcome. A timeout still ends the run (exit code 3).
    /// </summary>
    internal static class Supervisor
    {
        internal const string WorkerSwitch = "--worker";
        private const int MaxRestarts = 200;

        internal static int Run(string resultsPath, string filter)
        {
            var clock = Stopwatch.StartNew();
            var progressPath = resultsPath + ".running";
            var crashPath = resultsPath + ".unhandled";
            File.Delete(resultsPath);
            string resumeAfter = null;

            for (var restarts = 0; ; restarts++)
            {
                File.Delete(progressPath);
                File.Delete(crashPath);

                var start = new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false };
                foreach (var argument in new[] { WorkerSwitch, resultsPath, progressPath, crashPath, filter ?? string.Empty, resumeAfter ?? string.Empty })
                {
                    start.ArgumentList.Add(argument);
                }

                int exitCode;
                using (var worker = Process.Start(start))
                {
                    worker.WaitForExit();
                    exitCode = worker.ExitCode;
                }

                if (exitCode == 0 || exitCode == Program.TimeoutExitCode)
                {
                    return Program.Finish(resultsPath, clock, exitCode);
                }

                var running = File.Exists(progressPath) ? File.ReadAllText(progressPath).Trim() : string.Empty;
                if (running.Length == 0 || restarts >= MaxRestarts)
                {
                    // Not inside a test, or the suite keeps crashing: report the crash as the run's outcome.
                    Console.WriteLine($"Unhandled worker exit {exitCode} outside a test (after {restarts} restarts).");
                    Program.Finish(resultsPath, clock, exitCode);
                    return exitCode == 0 ? 1 : exitCode;
                }

                var detail = ReadCrashDetail(crashPath, running) ??
                    $"test process exited with code {exitCode} while the test was running";
                Console.WriteLine($"FAIL {running}: {detail}");
                File.AppendAllLines(resultsPath, new[] { $"Fail\t{running}\t{detail}" });
                resumeAfter = running;
            }
        }

        private static string ReadCrashDetail(string crashPath, string running)
        {
            if (!File.Exists(crashPath)) return null;

            var parts = File.ReadAllText(crashPath).Split('\t', 2);
            return parts.Length == 2 && parts[0] == running
                ? "unhandled exception on a thread the test started: " + parts[1].Trim()
                : null;
        }

        internal static IEnumerable<T> SkipThrough<T>(IEnumerable<T> tests, Func<T, string> name, string resumeAfter)
        {
            return string.IsNullOrEmpty(resumeAfter)
                ? tests
                : tests.SkipWhile(test => name(test) != resumeAfter).Skip(1);
        }
    }
}
