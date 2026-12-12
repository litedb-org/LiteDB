using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// Timed and cancellable waits for a named mutex that wake promptly on every platform.
    ///
    /// Without robust process-shared pthread mutexes .NET implements a named mutex with flock(2)
    /// (dotnet/runtime src/coreclr/pal/src/synchobj/mutex.cpp). That is macOS and FreeBSD, and also
    /// Linux builds whose cross-compile configuration does not mark robust mutexes functional
    /// (eng/native/tryrun.cmake lists x86, x64, s390x, armv6, loongarch64, ppc64le, riscv64, not
    /// arm64; measured on hosted Linux ARM64). There a finite WaitOne timeout cannot block on the
    /// lock: it tries, sleeps up to its timeout (at most 100 ms) and tries again, so a wait notices a
    /// release up to 100 ms late. Worse, while it waits it is registered as a timed waiter, and every
    /// untimed WaitOne() on the same mutex, in every process, then polls every 100 ms too.
    /// WaitOne(0) is one non-blocking try that registers nothing, so there these waits poll with it:
    /// every millisecond for the first 20 ms, every 2 ms up to 200 ms, then every 4 ms (a long wait
    /// costs a few hundred cheap tries per second, and a release is still noticed within 4 ms).
    /// Windows (kernel mutex) and Linux x64/x86 (pthread_mutex_timedlock) wake a timed waiter on
    /// release and keep WaitOne. Other architectures poll: correct everywhere, at most 4 ms late.
    /// </summary>
    internal static class SharedNamedMutexWait
    {
        internal static readonly bool PollsByDefault = !RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
            !(RuntimeInformation.IsOSPlatform(OSPlatform.Linux) &&
              (RuntimeInformation.ProcessArchitecture == Architecture.X64 || RuntimeInformation.ProcessArchitecture == Architecture.X86));

#if DEBUG || TESTING
        /// <summary>Test hook: finite blocking WaitOne calls (timeout above zero) this thread made here.</summary>
        [ThreadStatic] internal static int BlockingTimedWaits;
#endif

        /// <summary>The pause before the next try, by how long the wait has lasted.</summary>
        internal static int PauseMilliseconds(long waitedMilliseconds) =>
            waitedMilliseconds < 20 ? 1 : waitedMilliseconds < 200 ? 2 : 4;

        /// <summary>
        /// As <see cref="WaitHandle.WaitOne(TimeSpan)"/>, with the same deadline: true once owned, false
        /// when <paramref name="timeout"/> passed (after a last try). Throws
        /// <see cref="AbandonedMutexException"/> as WaitOne does.
        /// </summary>
        internal static bool WaitOne(Mutex mutex, TimeSpan timeout) => WaitOne(mutex, timeout, PollsByDefault);

        internal static bool WaitOne(Mutex mutex, TimeSpan timeout, bool polls)
        {
            // Zero is already a single try; Infinite blocks on the lock itself; any other negative
            // value throws exactly as before.
            if (!polls || timeout <= TimeSpan.Zero)
            {
#if DEBUG || TESTING
                if (timeout > TimeSpan.Zero) BlockingTimedWaits++;
#endif
                return mutex.WaitOne(timeout);
            }
            var clock = Stopwatch.StartNew();
            while (true)
            {
                if (mutex.WaitOne(0)) return true;
                var remaining = timeout - clock.Elapsed;
                if (remaining <= TimeSpan.Zero) return false;
                var pause = TimeSpan.FromMilliseconds(PauseMilliseconds(clock.ElapsedMilliseconds));
                Thread.Sleep(pause < remaining ? pause : remaining);
            }
        }

        /// <summary>
        /// Own <paramref name="mutex"/>, or throw <see cref="ObjectDisposedException"/> once
        /// <paramref name="cancelled"/> turns true. Every try comes before the cancellation check, so a
        /// free mutex is always taken. Without polling the wait blocks in slices of
        /// <paramref name="slice"/>, which then only bound how late a cancellation is noticed.
        /// Throws <see cref="AbandonedMutexException"/> as WaitOne does.
        /// </summary>
        internal static void WaitOrCancel(Mutex mutex, Func<bool> cancelled, bool polls, TimeSpan slice)
        {
            if (!polls)
            {
                while (true)
                {
#if DEBUG || TESTING
                    BlockingTimedWaits++;
#endif
                    if (mutex.WaitOne(slice)) return;
                    ThrowIfCancelled(cancelled);
                }
            }
            var clock = Stopwatch.StartNew();
            while (!mutex.WaitOne(0))
            {
                ThrowIfCancelled(cancelled);
                Thread.Sleep(PauseMilliseconds(clock.ElapsedMilliseconds));
            }
        }

        internal static void ThrowIfCancelled(Func<bool> cancelled)
        {
            if (cancelled()) throw new ObjectDisposedException(nameof(SharedEngine));
        }
    }
}
