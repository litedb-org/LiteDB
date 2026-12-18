using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;
using LiteDB.Client.Shared;

namespace LiteDB
{
    /// <summary>
    /// The explicit transaction handles of one database. Closing the database refuses new
    /// handles, waits for begins already admitted, and rolls back every handle that is still
    /// active before the engine is released. Completed handles unregister immediately.
    /// The wait for calls that still execute is bounded like the final close of a Shared
    /// connection (<see cref="CloseCallWait"/>): past it Dispose returns, and the close, then
    /// the release of the engine, continue on a background thread once those calls return.
    /// </summary>
    internal sealed class TransactionHandles
    {
        /// <summary>How long Dispose waits for handle calls executing on other threads: the bound of the final close.</summary>
        internal static readonly TimeSpan CloseCallWait = SharedEngine.DisposeCallWait;

        private readonly object _gate = new object();
        private readonly HashSet<LiteTransaction> _active = new HashSet<LiteTransaction>();
        private int _pending;
        private readonly CancellationTokenSource _begins = new CancellationTokenSource();
        private volatile bool _closed;
        // Set once a close passed its bound; that close and the release of the engine run on it.
        private Thread _finisher;
        private readonly ManualResetEventSlim _finished = new ManualResetEventSlim(false);

#if DEBUG || TESTING
        internal int ActiveCount { get { lock (_gate) return _active.Count; } }
#endif

        internal bool IsClosed => _closed;

        internal void ThrowIfClosed()
        {
            if (_closed) throw new ObjectDisposedException(nameof(LiteDatabase));
        }

        /// <summary>Admit one begin; it must end with <see cref="Register"/> or <see cref="Abandon"/>.</summary>
        internal Engine.TransactionBeginScope EnterPending()
        {
            lock (_gate)
            {
                if (_closed) throw new ObjectDisposedException(nameof(LiteDatabase));
                _pending++;
                return new Engine.TransactionBeginScope(_begins.Token);
            }
        }

        internal void Abandon()
        {
            lock (_gate)
            {
                _pending--;
                Monitor.PulseAll(_gate);
            }
        }

        /// <summary>Publish an admitted handle. A closing database rolls it back like the others.</summary>
        internal bool Register(LiteTransaction transaction)
        {
            lock (_gate)
            {
                if (_closed) return false;
                _pending--;
                _active.Add(transaction);
                Monitor.PulseAll(_gate);
                return true;
            }
        }

        internal void Completed(LiteTransaction transaction)
        {
            lock (_gate) _active.Remove(transaction);
        }

        /// <summary>
        /// Settle every handle. A call executing on another thread finishes first; closing from
        /// inside an executing handle call is rejected before any state changes.
        /// </summary>
        internal void ThrowIfClosingFromHandleCall()
        {
            lock (_gate)
            {
                if (_active.Any(transaction => transaction.IsExecutingOnCurrentThread))
                    throw new InvalidOperationException("Cannot close a database from inside its executing transaction handle operation.");
            }
        }

        /// <summary>
        /// Settle every handle, waiting at most <see cref="CloseCallWait"/> for calls executing on
        /// other threads (a user callback such as a lazy input or a custom stream may never return).
        /// Returns true when every handle settled here: the caller releases the engine. Past the
        /// bound it raises <see cref="SharedDiagnostics.DisposeHandleCallOverdue"/> and returns
        /// false: a background thread waits for those calls as an unbounded close would, rolls
        /// their handles back and then calls <paramref name="release"/> with the close failure,
        /// if any. No call is abandoned and the engine stays open under it until then. A later
        /// close waits for that thread within the same bound and returns false.
        /// </summary>
        internal bool Close(Action<Exception> release, string name)
        {
            this.ThrowIfClosingFromHandleCall();
            Thread finisher;
            lock (_gate)
            {
                _closed = true;
                finisher = _finisher;
            }
            _begins.Cancel();
            var clock = Stopwatch.StartNew();
            if (finisher != null)
            {
                if (!ReferenceEquals(finisher, Thread.CurrentThread) && !_finished.Wait(CloseCallWait))
                    SharedDiagnostics.HandleCallOverdue(name, clock.Elapsed);
                return false;
            }

            List<Exception> errors = null;
            if (this.Settle(clock, ref errors)) { Throw(errors); return true; }

            // A call still executes past the bound. Hand the rest of the close to a background
            // thread; it starts over from the registered handles, which is what remains.
            var failures = errors;
            void Finish()
            {
                Exception failure = null;
                try
                {
                    this.Settle(null, ref failures);
                    try { Throw(failures); } catch (Exception error) { failure = error; }
                    release(failure);
                }
                catch (Exception) { /* Dispose already returned; nothing can observe this close's failure. */ }
                finally { _finished.Set(); }
            }
            var thread = new Thread(Finish) { IsBackground = true, Name = "LiteDB transaction handle close" };
            lock (_gate) _finisher = thread;
            SharedDiagnostics.HandleCallOverdue(name, clock.Elapsed);
            try { thread.Start(); }
            catch (Exception)
            {
                // No thread could be started: finish on this one, as an unbounded close would.
                lock (_gate) _finisher = Thread.CurrentThread;
                Finish();
            }
            return false;
        }

        /// <summary>
        /// Roll back every registered handle. With a <paramref name="clock"/>, stop once it passes
        /// <see cref="CloseCallWait"/> while a begin or a call is still running and return false.
        /// </summary>
        private bool Settle(Stopwatch clock, ref List<Exception> errors)
        {
            bool Overdue(out int left)
            {
                left = clock == null ? Timeout.Infinite : (int)Math.Max(0, (CloseCallWait - clock.Elapsed).TotalMilliseconds);
                return left == 0;
            }

            while (true)
            {
                LiteTransaction[] active;
                lock (_gate)
                {
                    while (_active.Count == 0 && _pending != 0)
                    {
                        if (Overdue(out var left)) return false;
                        Monitor.Wait(_gate, left);
                    }
                    if (_active.Count == 0) return true;
                    active = _active.ToArray();
                }
                // An executing call may wait for a lock of an idle handle. Once a handle refuses
                // new calls, idle stays idle: keep rolling back idle handles, and only wait (briefly,
                // then look again) while every remaining handle executes.
                foreach (var transaction in active) transaction.RefuseNewCalls();
                var remaining = new List<LiteTransaction>(active);
                while (remaining.Count != 0)
                {
                    var transaction = remaining.FirstOrDefault(t => !t.IsExecuting);
                    if (transaction == null)
                    {
                        if (Overdue(out var left)) return false;
                        remaining[0].WaitForCallExit(Math.Min(10, left == Timeout.Infinite ? 10 : left));
                        continue;
                    }
                    remaining.Remove(transaction);
                    try { transaction.CloseForDatabase(); }
                    catch (Exception error) { (errors ??= new List<Exception>()).Add(error); }
                    finally { this.Completed(transaction); }
                }
            }
        }

        private static void Throw(List<Exception> errors)
        {
            if (errors == null) return;
            for (var i = 1; i < errors.Count; i++) errors[0].Data["LiteDB.TransactionCloseCleanup." + i] = errors[i];
            ExceptionDispatchInfo.Capture(errors[0]).Throw();
        }
    }
}
