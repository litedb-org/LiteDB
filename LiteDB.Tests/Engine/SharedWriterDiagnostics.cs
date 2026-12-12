using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using LiteDB.Client.Shared;
using Microsoft.Win32.SafeHandles;
using static LiteDB.Tests.Engine.SharedWriterWatchdog;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Read-only evidence about a Shared connection's writer ownership for a failing test. Every
    /// part is best effort: a value that cannot be read is reported as such, never thrown.
    /// </summary>
    internal static class SharedWriterDiagnostics
    {
        private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan CaptureWait = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan CpuSample = TimeSpan.FromMilliseconds(250);

        public static void Connection(StringBuilder text, string label, SharedEngine engine)
        {
            text.AppendLine($"Connection '{label}':");
            text.AppendLine("  writer owner: " + Safe(() => Owner(engine.MutexOwner)));
            text.AppendLine("  engine: " + Safe(() => Engine(engine)));
            var owner = engine.MutexOwner;
            var turn = Safe(() => Field<Mutex>(Field<object>(owner, "_turnstile"), "_turn"), (Mutex)null);
            text.AppendLine($"  native mutex: {Probe(owner.Mutex)}; turnstile: {Probe(turn)}");
            foreach (var role in new[] { "_owner", "_holder" })
            {
                var thread = ThreadField(owner, role);
                if (thread != null && thread != Thread.CurrentThread)
                    text.AppendLine($"  {role.TrimStart('_')} thread T{thread.ManagedThreadId} stack: {StackOf(thread)}");
            }
        }

        private static string Owner(SharedMutexOwner owner)
        {
            var sync = Field<object>(owner, "_sync");
            var locked = Monitor.TryEnter(sync, LockWait);
            try
            {
                var thread = Field<Thread>(owner, "_owner");
                var scoped = Field<Thread>(Field<object>(owner, "_scope"), "Owner");
                var holder = Field<Thread>(owner, "_holder");
                return (locked ? "" : "(read without its lock) ") +
                    $"owner={Describe(thread)}{(thread == Thread.CurrentThread ? " (the test thread)" : "")}, " +
                    $"recursion={Field<int>(owner, "_recursion")}, generation={Field<int>(owner, "_generation")}, " +
                    $"direct={Describe(scoped)}, holder={Describe(holder)}, holderHeld={Field<bool>(owner, "_held")}, " +
                    $"pending={Field<object>(owner, "_command")}, " +
                    $"gate={Field<SemaphoreSlim>(owner, "_gate").CurrentCount}, " +
                    $"releaseInFlight={!Field<ManualResetEventSlim>(owner, "_released").IsSet}";
            }
            finally { if (locked) Monitor.Exit(sync); }
        }

        private static string Engine(SharedEngine engine)
        {
            // The connection guards its counts with _useLock; a stuck holder must not block the report.
            var sync = Field<object>(engine, "_useLock");
            var locked = Monitor.TryEnter(sync, LockWait);
            try
            {
                var admitted = new List<string>();
                foreach (var pair in Field<Dictionary<int, int>>(engine, "_admitted")) admitted.Add($"T{pair.Key}x{pair.Value}");
                return (locked ? "" : "(read without its lock) ") +
                    $"transactionRunning={Field<bool>(engine, "_transactionRunning")}, " +
                    $"transactionThread=T{Field<Thread>(engine, "_transactionThread")?.ManagedThreadId ?? 0}, " +
                    $"databaseUsers={Field<int>(engine, "_databaseUsers")}, " +
                    $"admittedCalls={Field<int>(engine, "_admittedCalls")} [{string.Join(", ", admitted)}], " +
                    $"mutexWaiters={Field<int>(engine, "_mutexWaiters")}, " +
                    $"coreOpen={Field<object>(engine, "_engine") != null}, " +
                    $"transactionUse={Field<object>(engine, "_transactionUse") != null}, " +
                    $"disposed={Field<int>(engine, "_disposed")}, pin={Pin(engine)}";
            }
            finally { if (locked) Monitor.Exit(sync); }
        }

        private static string Pin(SharedEngine engine)
        {
            var pin = Field<SharedMutexPin>(engine, "_pin");
            return pin == null ? "none" : $"owner={Describe(pin.Owner)}, " +
                $"operations={Field<int>(pin, "_operations")}, holds={Field<int>(pin, "_holds")}";
        }

        private static string Describe(Thread thread) =>
            thread == null ? "none" : $"T{thread.ManagedThreadId} '{thread.Name}' alive={thread.IsAlive}";

        /// <summary>
        /// Whether anybody holds the connection's native mutex, read without acquiring it. Acquiring
        /// would consume an abandoned-owner notification that the next writer relies on (its
        /// recovery retries), and could take a free mutex ahead of a queued waiter. Windows reports
        /// the mutant state directly; elsewhere it is not probed and the owner fields stand alone.
        /// </summary>
        public static string Probe(Mutex mutex)
        {
            if (mutex == null) return "unknown";
            if (!IsWindows) return "not probed (observing it would require acquiring it)";
            try
            {
                var status = NtQueryMutant(mutex.SafeWaitHandle, 0, out var info, Marshal.SizeOf<MutantBasicInformation>(), out _);
                if (status != 0) return $"unavailable (NtQueryMutant status 0x{status:X8})";
                var state = info.CurrentCount > 0 ? "free" : $"HELD (count {info.CurrentCount})";
                return info.AbandonedState ? state + ", abandoned" : state;
            }
            catch (Exception ex) { return $"unavailable ({ex.GetType().Name}: {ex.Message})"; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MutantBasicInformation
        {
            public int CurrentCount;
            [MarshalAs(UnmanagedType.U1)] public bool OwnedByCaller;
            [MarshalAs(UnmanagedType.U1)] public bool AbandonedState;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQueryMutant(SafeWaitHandle handle, int informationClass,
            out MutantBasicInformation information, int length, out int returnLength);

        /// <summary>The worker's native state and CPU use, where the platform reports them.</summary>
        public static string NativeThread(int osId)
        {
            if (osId == 0) return "native state unavailable on this platform";
            var first = Sample(osId);
            Thread.Sleep(CpuSample);
            var second = Sample(osId);
            if (first == null || second == null) return "native thread not found";
            return $"native {second.Item1}, cpu total {second.Item2.TotalMilliseconds:F0} ms, " +
                $"cpu over the last {CpuSample.TotalMilliseconds:F0} ms {(second.Item2 - first.Item2).TotalMilliseconds:F0} ms";
        }

        private static Tuple<string, TimeSpan> Sample(int osId)
        {
            try
            {
                using (var process = System.Diagnostics.Process.GetCurrentProcess())
                {
                    foreach (ProcessThread thread in process.Threads)
                    {
                        if (thread.Id != osId) continue;
                        var state = thread.ThreadState == System.Diagnostics.ThreadState.Wait
                            ? "Wait/" + thread.WaitReason
                            : thread.ThreadState.ToString();
                        return Tuple.Create(state, thread.TotalProcessorTime);
                    }
                }
            }
            catch (Exception) { /* Reported as not found. */ }
            return null;
        }

        public static string Process() => Safe(() =>
        {
            using (var process = System.Diagnostics.Process.GetCurrentProcess())
                return $"cpu {process.TotalProcessorTime.TotalMilliseconds:F0} ms, threads {process.Threads.Count}, " +
                    $"processors {Environment.ProcessorCount}, gc {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}, " +
                    $"runtime {Environment.Version}";
        });

        /// <summary>
        /// Another thread's managed stack. .NET Framework can capture it while the thread is
        /// briefly suspended; later runtimes offer no in-process API for that. The suspension is
        /// bounded: when the capture does not finish in time, the thread is resumed before this
        /// returns, so a caller never continues (or disposes) while the thread stays suspended.
        /// </summary>
        public static string StackOf(Thread thread) => StackOf(thread, CaptureWait);

        internal static string StackOf(Thread thread, TimeSpan timeout)
        {
            if (thread == null) return "none";
            if (!thread.IsAlive) return "thread exited";
#if NETFRAMEWORK
            var gate = new object();
            var suspended = false;
            var abandoned = false;
            string result = null;
            var capture = new Thread(() =>
            {
                try
                {
                    // Suspend outside the lock: it waits for the thread to reach a safe point.
                    thread.Suspend();
                    lock (gate)
                    {
                        if (abandoned) { thread.Resume(); return; }
                        suspended = true;
                    }
                    AfterSuspend?.Invoke();
                    result = Environment.NewLine + new StackTrace(thread, true);
                }
                catch (Exception ex) { result = $"unavailable ({ex.GetType().Name}: {ex.Message})"; }
                finally
                {
                    lock (gate)
                    {
                        if (suspended) { suspended = false; thread.Resume(); }
                    }
                }
            }) { IsBackground = true };
            capture.Start();
            if (capture.Join(timeout)) return result;
            lock (gate)
            {
                abandoned = true;
                if (suspended) { suspended = false; thread.Resume(); }
            }
            return $"timed out after {timeout.TotalMilliseconds:F0} ms (thread resumed)";
#else
            return "unavailable on this runtime (no in-process capture of another thread's stack)";
#endif
        }

#if NETFRAMEWORK
        /// <summary>Test hook: runs on the capture thread while the target thread is suspended.</summary>
        internal static Action AfterSuspend;
#endif

        private static string OnFreshThread(Func<string> read)
        {
            string result = null;
            var capture = new Thread(() => result = Safe(read)) { IsBackground = true };
            capture.Start();
            return capture.Join(CaptureWait) ? result : "timed out";
        }

        private static string Safe(Func<string> read)
        {
            try { return read(); }
            catch (Exception ex) { return $"unavailable ({ex.GetType().Name}: {ex.Message})"; }
        }

        private static T Safe<T>(Func<T> read, T fallback)
        {
            try { return read(); }
            catch (Exception) { return fallback; }
        }

        private static Thread ThreadField(object value, string name) => Safe(() => Field<Thread>(value, name), (Thread)null);
    }
}
