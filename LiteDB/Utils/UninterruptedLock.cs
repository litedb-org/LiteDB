using System;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Utils
{
    /// <summary>
    /// A lock for work that must not be skipped: a release, a publication, a completion, a close. An
    /// interrupted thread takes it too, and gets its interrupt back when it leaves. An ordinary lock that
    /// has to wait throws instead, and what it protects never happens: whoever waits for that waits for ever.
    /// A wait that may end by an interrupt keeps the ordinary form (docs/rules/storage-ownership.md).
    /// </summary>
    internal readonly struct UninterruptedLock : IDisposable
    {
        private enum Mode : byte { Monitor, Read, Write }

        private readonly object _gate;
        private readonly Mode _mode;
        private readonly bool _interrupted;

        private UninterruptedLock(object gate, Mode mode, bool interrupted)
        {
            _gate = gate;
            _mode = mode;
            _interrupted = interrupted;
        }

        /// <summary>False for the default value, whose <see cref="Dispose"/> does nothing.</summary>
        internal bool Taken => _gate != null;

        internal static UninterruptedLock Enter(object gate) =>
            // A free monitor is taken without waiting, so there is nothing to interrupt.
            Monitor.TryEnter(gate) ? new UninterruptedLock(gate, Mode.Monitor, false) : Wait(gate, Mode.Monitor);

        internal static UninterruptedLock EnterRead(ReaderWriterLockSlim gate) => Wait(gate, Mode.Read);

        internal static UninterruptedLock EnterWrite(ReaderWriterLockSlim gate) => Wait(gate, Mode.Write);

        private static UninterruptedLock Wait(object gate, Mode mode)
        {
            var interrupted = false;
            while (true)
            {
                try
                {
                    if (mode == Mode.Monitor) Monitor.Enter(gate);
                    else if (mode == Mode.Read) ((ReaderWriterLockSlim)gate).EnterReadLock();
                    else ((ReaderWriterLockSlim)gate).EnterWriteLock();
                    return new UninterruptedLock(gate, mode, interrupted);
                }
                catch (ThreadInterruptedException)
                {
                    interrupted = true;
#if DEBUG || TESTING
                    EntryInterrupted?.Invoke();
#endif
                }
            }
        }

        public void Dispose()
        {
            if (_gate == null) return;
            var interrupted = _interrupted;
            if (_mode == Mode.Monitor) Monitor.Exit(_gate);
            else ExitSlim((ReaderWriterLockSlim)_gate, _mode, ref interrupted);
            if (interrupted) Thread.CurrentThread.Interrupt();
        }

        // The runtime's lock guards its own fields with a spin lock that may sleep, so leaving it can be
        // interrupted as well: always before anything changed.
        private static void ExitSlim(ReaderWriterLockSlim gate, Mode mode, ref bool interrupted)
        {
            while (true)
            {
                try
                {
                    if (mode == Mode.Read) gate.ExitReadLock();
                    else gate.ExitWriteLock();
                    return;
                }
                catch (ThreadInterruptedException) { interrupted = true; }
            }
        }

        /// <summary>
        /// Repeat a wait until no interrupt ends it, then give the interrupt back. Only for waits that change
        /// nothing when they throw: a try of a mutex, a wait for an event. It allocates: no hot path.
        /// </summary>
        internal static T Finish<T>(Func<T> wait)
        {
            var interrupted = false;
            try
            {
                while (true)
                {
                    try { return wait(); }
                    catch (ThreadInterruptedException)
                    {
                        interrupted = true;
#if DEBUG || TESTING
                        EntryInterrupted?.Invoke();
#endif
                    }
                }
            }
            finally { if (interrupted) Thread.CurrentThread.Interrupt(); }
        }

        /// <summary>For a handler that ends every failure here, an interrupt too: the thread gets that one back.</summary>
        internal static void HandBack(Exception error)
        {
            if (error is ThreadInterruptedException) Thread.CurrentThread.Interrupt();
        }

        /// <summary>As <see cref="Finish{T}"/>, for a step that can be repeated as a whole.</summary>
        internal static void Finish(Action step) => Finish(() => { step(); return true; });

        /// <summary>
        /// Set an event other threads wait for. A waiter that is just going to sleep holds the event's own
        /// lock, and an interrupt there would leave it asleep. Setting twice changes nothing.
        /// </summary>
        internal static void Set(ManualResetEventSlim signal)
        {
            var interrupted = false;
            while (true)
            {
                try
                {
                    signal.Set();
                    if (interrupted) Thread.CurrentThread.Interrupt();
                    return;
                }
                catch (ThreadInterruptedException) { interrupted = true; }
            }
        }

        /// <summary>As <see cref="Set"/>: a waiter can hold the semaphore's own lock.</summary>
        internal static void Release(SemaphoreSlim gate)
        {
            var interrupted = false;
            while (true)
            {
                try
                {
                    gate.Release();
                    if (interrupted) Thread.CurrentThread.Interrupt();
                    return;
                }
                catch (ThreadInterruptedException) { interrupted = true; }
            }
        }

        /// <summary>Wait for an event that is set by a thread that finishes soon, not by the application.</summary>
        internal static void Wait(ManualResetEventSlim signal) => Wait(signal, Timeout.InfiniteTimeSpan);

        /// <summary>As <see cref="Wait(ManualResetEventSlim)"/>, at most <paramref name="limit"/>. False when that passed.</summary>
        internal static bool Wait(ManualResetEventSlim signal, TimeSpan limit)
        {
            if (signal.IsSet) return true;
            var waited = System.Diagnostics.Stopwatch.StartNew();
            return Finish(() =>
            {
                if (limit == Timeout.InfiniteTimeSpan) return signal.Wait(limit);
                var left = limit - waited.Elapsed;
                return signal.Wait(left > TimeSpan.Zero ? left : TimeSpan.Zero);
            });
        }

        /// <summary>
        /// <see cref="Monitor.Wait(object)"/> on a gate this thread holds, until <paramref name="done"/>:
        /// an interrupt does not end it and is given back afterwards.
        /// </summary>
        internal static void WaitUntil(object gate, Func<bool> done) => WaitUntil(gate, Timeout.InfiniteTimeSpan, done);

        /// <summary>As <see cref="WaitUntil(object, Func{bool})"/>, at most <paramref name="limit"/>. False when that passed.</summary>
        internal static bool WaitUntil(object gate, TimeSpan limit, Func<bool> done)
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            var interrupted = false;
            try
            {
                while (!done())
                {
                    var left = limit;
                    if (limit != Timeout.InfiniteTimeSpan && (left -= waited.Elapsed) <= TimeSpan.Zero) return false;
                    try { Monitor.Wait(gate, left); }
                    catch (ThreadInterruptedException)
                    {
                        interrupted = true;
#if DEBUG || TESTING
                        EntryInterrupted?.Invoke();
#endif
                    }
                }
                return true;
            }
            finally { if (interrupted) Thread.CurrentThread.Interrupt(); }
        }

#if DEBUG || TESTING
        /// <summary>Test hook: a wait of this helper caught an interrupt of the calling thread and goes on.</summary>
        internal static Action EntryInterrupted;
#endif
    }
}
