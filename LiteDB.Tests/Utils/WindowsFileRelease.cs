#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using LiteDB.Client.Shared;

namespace LiteDB.Tests
{
    /// <summary>Bounded accommodation for Windows sharing locks after native process death.</summary>
    internal static class WindowsFileRelease
    {
        internal static bool IsWindows => Environment.OSVersion.Platform == PlatformID.Win32NT;

        internal static void Retry(Action action, int timeoutMilliseconds = 3000)
        {
            var elapsed = Stopwatch.StartNew();
            ExceptionDispatchInfo? firstFailure = null;
            while (true)
            {
                try
                {
                    action();
                    return;
                }
                catch (IOException ex) when (IsWindows && IsSharingViolation(ex))
                {
                    if (firstFailure == null) firstFailure = ExceptionDispatchInfo.Capture(ex);
                    var remaining = timeoutMilliseconds - elapsed.ElapsedMilliseconds;
                    if (remaining <= 0) firstFailure.Throw();
                    Thread.Sleep((int)Math.Min(25, remaining));
                }
            }
        }

        internal static bool IsSharingViolation(IOException error) =>
            error.HResult == unchecked((int)0x80070020) || error.HResult == unchecked((int)0x80070021);

        // Open, never create/delete/truncate: crash evidence must remain intact for recovery assertions.
        // A missing path is already released (including DeleteOnClose reader leases).
        internal static void WaitForFiles(IEnumerable<string> paths, int timeoutMilliseconds = 5000)
        {
            if (!IsWindows) return;
            Retry(() =>
            {
                foreach (var path in paths)
                {
                    try
                    {
                        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                }
            }, timeoutMilliseconds);
        }

        internal static void ReleaseIdleInDirectory(string path)
        {
#if NET8_0_OR_GREATER
            if (Directory.Exists(path)) LiteDB.Client.Shared.SharedParticipantRegistry.ReleaseIdleInDirectory(path);
#endif
        }

        internal static void DeleteDirectory(string path)
        {
            ReleaseIdleInDirectory(path);
            Retry(() => Directory.Delete(path, true));
        }

        // Call only after every intentional participant has closed. Process exit and
        // SafeHandle.Close do not guarantee synchronous Windows byte-range release.
        // Probe the actual range without opening/recovering/mutating database storage.
        internal static void WaitForNativeAdmission(string filename, int timeoutMilliseconds = 5000)
        {
            if (!IsWindows) return;
            var elapsed = Stopwatch.StartNew();
            var attempts = 0;
            using var probe = new DatabaseFileLock(filename, true, false, qualify: false);
            while (true)
            {
                attempts++;
                if (probe.TryLock(DatabaseFileLock.Admission, exclusive: true))
                {
                    probe.Unlock(DatabaseFileLock.Admission);
                    Console.WriteLine("Windows native admission released: attempts=" + attempts +
                        " elapsedMs=" + elapsed.Elapsed.TotalMilliseconds.ToString("F3",
                            System.Globalization.CultureInfo.InvariantCulture));
                    return;
                }
                var remaining = timeoutMilliseconds - elapsed.ElapsedMilliseconds;
                if (remaining <= 0)
                    throw new IOException("Windows native admission remained locked after " +
                        elapsed.ElapsedMilliseconds + " ms: " + filename);
                Thread.Sleep((int)Math.Min(1, remaining));
            }
        }

        // A surviving participant keeps the shared files open, so an exclusive open cannot prove that a killed
        // child released its byte-range locks. Poll the range the caller's assertion depends on instead. Windows
        // releases a dead process's ranges asynchronously after its exit; Linux and macOS release them before the
        // exit is observable, so there a single probe decides and the caller's own assertion reports a held range.
        internal static void WaitForDeadOwnerRelease(Func<bool> released, string range, int timeoutMilliseconds = 5000)
        {
            var elapsed = Stopwatch.StartNew();
            var attempts = 0;
            while (true)
            {
                attempts++;
                if (released())
                {
                    if (IsWindows)
                        Console.WriteLine("Windows dead-owner range released: " + range + " attempts=" + attempts +
                            " elapsedMs=" + elapsed.Elapsed.TotalMilliseconds.ToString("F3",
                                System.Globalization.CultureInfo.InvariantCulture));
                    return;
                }
                if (!IsWindows) return;
                var remaining = timeoutMilliseconds - elapsed.ElapsedMilliseconds;
                if (remaining <= 0)
                    throw new IOException("Windows dead-owner range " + range + " remained held " +
                        elapsed.ElapsedMilliseconds + " ms after the process exit (" + attempts + " probes).");
                Thread.Sleep((int)Math.Min(1, remaining));
            }
        }
    }
}
