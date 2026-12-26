#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// The process-wide ticker of idle Shared participants and the drain worker (linger design
    /// 5.3, 5.4). One lock <c>L</c> guards the set of idle participants and the armed flag;
    /// whenever <c>L</c> is free, the set is non-empty only if the one-shot timer is armed. The
    /// tick only changes state: a due participant leaves the idle state under its own gate
    /// (T3) and its drain runs on a worker thread, never on the timer. <c>L</c> is never held
    /// while a participant is evaluated or drained, so the order is participant gate, then L.
    /// </summary>
    internal static class SharedIdleTicker
    {
        /// <summary>At most this many idle participants per process; the one idle longest leaves first.</summary>
        internal const int Cap = 8;
        internal const int TickMilliseconds = 20;

        private static readonly object L = new object();
        // Idle order, oldest first. One entry per idle interval.
        private static readonly List<Entry> Set = new List<Entry>();
        private static Timer _timer;
        private static bool _armed, _shutdown;
        // Participants whose close began from idle (T3) and has not finished: they still hold
        // their mapping, admission and descriptors, so they count against the cap (I9).
        private static int _draining;
        // Callbacks never overlap (one-shot timer); a test's manual tick is serialized with them.
        private static readonly object TickGate = new object();

        internal sealed class Entry
        {
            internal readonly SharedMemoryReaderTable Table;
            internal readonly long Interval;
            internal Entry(SharedMemoryReaderTable table, long interval) { Table = table; Interval = interval; }
        }

#if DEBUG || TESTING
        /// <summary>Tests: the clock deadlines and ticks use (default <see cref="Environment.TickCount64"/>).</summary>
        internal static Func<long> Clock;
        /// <summary>
        /// Tests: "evaluate" (per participant, may throw), "evaluated" (after the last evaluation,
        /// before the re-arm decision), "queued", "drain" (on the worker), "cap" (eviction chosen).
        /// </summary>
        internal static Action<string, SharedMemoryReaderTable> TickerStage;
        internal static long Now => Clock?.Invoke() ?? Environment.TickCount64;
#else
        internal static long Now => Environment.TickCount64;
#endif

        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        private static void Stage(string stage, SharedMemoryReaderTable table)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint("TickerStage");
            TickerStage?.Invoke(stage, table);
#endif
        }

        /// <summary>
        /// T1, under the participant's gate. False after shutdown (exit or unload) or when no
        /// timer can be armed: the participant then does not linger.
        /// </summary>
        internal static bool Register(SharedMemoryReaderTable table, long interval)
        {
            using (UninterruptedLock.Enter(L))
            {
                if (_shutdown) return false;
                // I9: at most Cap idle and Cap + 1 holding resources. While earlier drains are
                // still running, a new idle entry would only queue another one behind them.
                if (Set.Count + _draining > Cap)
                {
                    Reachability.Sometimes("refusal:linger-cap-full");
                    return false;
                }
                var entry = new Entry(table, interval);
                Set.Add(entry);
                if (_armed) return true;
                try { Arm(); }
                catch
                {
                    Set.Remove(entry);
                    throw;
                }
                return true;
            }
        }

        /// <summary>
        /// T3, under the participant's gate: it leaves the idle set and its drain is counted in
        /// one step under L, so a concurrent Register never sees it in neither (I9).
        /// </summary>
        internal static void LeaveForDrain(SharedMemoryReaderTable table)
        {
            using (UninterruptedLock.Enter(L))
            {
                Set.RemoveAll(entry => ReferenceEquals(entry.Table, table));
                _draining++;
            }
            Stage("left-idle", table);
        }

        /// <summary>Under the participant's gate: a close that began from idle finished.</summary>
        internal static void DrainEnded() { using (UninterruptedLock.Enter(L)) _draining--; }

        /// <summary>T2 and T3, under the participant's gate.</summary>
        internal static void Unregister(SharedMemoryReaderTable table)
        {
            using (UninterruptedLock.Enter(L)) Set.RemoveAll(entry => ReferenceEquals(entry.Table, table));
        }

        // Caller holds L.
        private static void Arm()
        {
            _timer ??= SharedBackground.CreateTimer(_ => Callback(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _timer.Change(TickMilliseconds, Timeout.Infinite);
            _armed = true;
        }

        private static void Callback()
        {
            // An exception that leaves a timer callback ends the process.
            try { Tick(); }
            catch (Exception) { /* Tick already re-armed or disarmed in its finally. */ }
        }

        /// <summary>One tick. Tests call it directly with an injected clock.</summary>
        internal static void Tick()
        {
            using (UninterruptedLock.Enter(TickGate))
            {
                try
                {
                    if (UnloadDetected()) return;
                    Entry[] copy;
                    using (UninterruptedLock.Enter(L)) copy = Set.ToArray();
                    var now = Now;
                    foreach (var entry in copy)
                    {
                        try
                        {
                            Stage("evaluate", entry.Table);
                            entry.Table.TickIdle(entry.Interval, now);
                        }
                        catch (Exception)
                        {
                            // A participant whose evaluation throws is due: it must not stay idle
                            // with nothing watching it, and the others are unaffected.
                            Reachability.Sometimes("refusal:linger-tick-evaluation-failed");
                            try { entry.Table.TickIdle(entry.Interval, long.MaxValue); }
                            catch (Exception) { /* The next tick tries again: the entry is still registered. */ }
                        }
                    }
                    Stage("evaluated", null);
                }
                finally
                {
                    // A registration that raced the evaluation is in the set by now, so there is
                    // no moment at which an idle participant has no armed timer.
                    using (UninterruptedLock.Enter(L))
                    {
                        if (Set.Count != 0 && !_shutdown)
                        {
                            try { Arm(); }
                            catch (Exception) { _armed = false; }
                        }
                        else _armed = false;
                    }
                }
            }
        }

        /// <summary>
        /// After T1, with no participant gate held: at most <see cref="Cap"/> idle participants.
        /// The oldest leaves the idle state here and its drain is queued, so this caller never
        /// waits for, or runs, another database's final close.
        /// </summary>
        internal static void EnforceCap()
        {
            try
            {
                while (true)
                {
                    Entry victim;
                    using (UninterruptedLock.Enter(L))
                    {
                        if (Set.Count <= Cap) return;
                        victim = Set[0];
                    }
                    Stage("cap", victim.Table);
                    // Remove an entry only on a completed transition: an evicted participant left
                    // the set when it began to close (LeaveForDrain), and an entry that no longer
                    // matches its idle interval is stale. An eviction that failed before that keeps
                    // the participant registered for the ticker.
                    if (!victim.Table.EvictForCap(victim.Interval)) using (UninterruptedLock.Enter(L)) Set.Remove(victim);
                }
            }
            catch (Exception) { /* Never fail the Dispose that caused it; the oldest expires anyway. */ }
        }

        // ---- Unload of a collectible load context ----

        private static readonly System.Runtime.Loader.AssemblyLoadContext Context =
            System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(SharedIdleTicker).Assembly);
        // No public API says that a load context is unloading. Its Unloading event is raised while
        // the context is still Alive, and a handler subscribed during that event (the registry's,
        // when the first use of linger happens inside another Unloading handler) never runs. The
        // runtime's private state is Unloading right after the event; read it only in a collectible
        // context. If the field is missing the participant still leaves at its deadline.
        private static readonly System.Reflection.FieldInfo ContextState = Context != null && Context.IsCollectible
            ? typeof(System.Runtime.Loader.AssemblyLoadContext).GetField("_state",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            : null;
        private static int _unloadHandled;

        /// <summary>
        /// The tick, under TickGate: this context is unloading and the registry's own Unloading
        /// handler did not run. Refuse new idle entries (so this tick does not re-arm) and do what
        /// that handler does on a background thread, never on the timer.
        /// </summary>
        private static bool UnloadDetected()
        {
            try
            {
                if (ContextState == null || Convert.ToInt32(ContextState.GetValue(Context)) == 0) return false;
            }
            catch (Exception) { return false; }
            BeginShutdown();
            if (Interlocked.Exchange(ref _unloadHandled, 1) != 0) return true;
            Reachability.Sometimes("situation:linger-unload-detected-by-tick");
            try { SharedBackground.Start(new Thread(SharedParticipantRegistry.ReleaseAfterUnload) { IsBackground = true, Name = WorkerName + " (unload)" }); }
            catch (Exception) { SharedParticipantRegistry.ReleaseAfterUnload(); }
            return true;
        }

        // ---- Drain worker ----

        private static readonly object WorkGate = new object();
        private static readonly Queue<Work> Quick = new Queue<Work>(), Slow = new Queue<Work>();
        private static Thread _quickThread, _slowThread;

        private readonly struct Work
        {
            internal readonly SharedMemoryReaderTable Table;
            internal readonly SharedIdleStamp Stamp;
            internal Work(SharedMemoryReaderTable table, SharedIdleStamp stamp) { Table = table; Stamp = stamp; }
        }

        /// <summary>
        /// Hand a participant that already left the idle state (T3) to the worker. A drain whose
        /// stamp words still match opens no storage and goes to its own lane, so a coordinated
        /// drain that waits for main or sweeps never delays it. Never throws: if no thread can be
        /// started the drain runs here, because a participant that began to close must close.
        /// </summary>
        internal static void Queue(SharedMemoryReaderTable table, SharedIdleStamp stamp, bool storageFree)
        {
            try
            {
                using (UninterruptedLock.Enter(WorkGate))
                {
                    Stage("queued", table);
                    var lane = storageFree ? Quick : Slow;
                    lane.Enqueue(new Work(table, stamp));
                    if ((storageFree ? _quickThread : _slowThread) != null) return;
                    try { StartLane(storageFree); }
                    catch
                    {
                        // No thread serves this lane, so it holds only this participant.
                        lane.Clear();
                        throw;
                    }
                }
            }
            catch (Exception)
            {
                Reachability.Sometimes("refusal:linger-drain-worker-unavailable");
                table.DrainQueued(stamp);
            }
        }

        internal const string WorkerName = "LiteDB Shared drain";

        // Caller holds WorkGate and found no thread serving the lane.
        private static void StartLane(bool storageFree)
        {
            var lane = storageFree ? Quick : Slow;
            var worker = new Thread(() => Run(lane, storageFree))
            {
                IsBackground = true,
                Name = storageFree ? WorkerName + " (unchanged)" : WorkerName
            };
            SharedBackground.Start(worker);
            if (storageFree) _quickThread = worker; else _slowThread = worker;
        }

        private static void Run(Queue<Work> lane, bool storageFree)
        {
            while (true)
            {
                Work work;
                using (UninterruptedLock.Enter(WorkGate))
                {
                    var owner = storageFree ? _quickThread : _slowThread;
                    if (!ReferenceEquals(owner, Thread.CurrentThread))
                    {
                        // Handed its lane to another thread (LeavingQuickLane) and finished that drain.
                        _detached--;
                        Monitor.PulseAll(WorkGate);
                        return;
                    }
                    if (lane.Count == 0)
                    {
                        if (storageFree) _quickThread = null; else _slowThread = null;
                        Monitor.PulseAll(WorkGate);
                        return;
                    }
                    work = lane.Dequeue();
                }
                try
                {
                    Stage("drain", work.Table);
                    work.Table.DrainQueued(work.Stamp);
                }
                catch (Exception) { /* A drain never ends the worker; final close keeps its own fences. */ }
            }
        }

        // Former unchanged-lane threads still finishing the drain that made them leave.
        private static int _detached;

        /// <summary>
        /// A drain is about to open storage or wait for another process (the content words moved
        /// after its lane was chosen, or its sweep waits for the bootstrap mutex). On the
        /// unchanged lane, hand the lane to a new thread first, so the participants queued behind
        /// this one are not delayed by it. Anywhere else, nothing. Never throws.
        /// </summary>
        internal static void LeavingQuickLane()
        {
            try
            {
                using (UninterruptedLock.Enter(WorkGate))
                {
                    if (!ReferenceEquals(_quickThread, Thread.CurrentThread)) return;
                    Reachability.Sometimes("situation:linger-drain-left-unchanged-lane");
                    _quickThread = null;
                    _detached++;
                    if (Quick.Count == 0) return;
                    try { StartLane(storageFree: true); }
                    catch (Exception)
                    {
                        // Keep serving the lane from here rather than strand what is queued.
                        _detached--;
                        _quickThread = Thread.CurrentThread;
                    }
                }
            }
            catch (Exception) { /* Only latency is at stake. */ }
        }

        /// <summary>
        /// Process exit and assembly unload, before idle participants are released: from now on
        /// nothing enters the idle state (a last release closes at once), so the release scan
        /// cannot miss a participant that became idle behind it.
        /// </summary>
        internal static void BeginShutdown()
        {
            using (UninterruptedLock.Enter(L)) _shutdown = true;
        }

        /// <summary>
        /// Process exit and assembly unload, after the idle participants were released: dispose
        /// the timer, unconditionally, and give drains that are still running the rest of
        /// <paramref name="budget"/>. Worker threads are background threads and exit when their
        /// lanes are empty, so nothing keeps a collectible context alive.
        /// </summary>
        internal static void Shutdown(TimeSpan budget)
        {
            using (UninterruptedLock.Enter(L))
            {
                _shutdown = true;
                _armed = false;
                Set.Clear();
                SharedBackground.End(_timer);
                _timer = null;
            }
            using (UninterruptedLock.Enter(WorkGate))
                UninterruptedLock.WaitUntil(WorkGate, budget, () => _quickThread == null && _slowThread == null && _detached == 0);
        }

#if DEBUG || TESTING
        internal static int Count { get { using (UninterruptedLock.Enter(L)) return Set.Count; } }
        internal static bool Armed { get { using (UninterruptedLock.Enter(L)) return _armed; } }
        internal static bool IsShutdown { get { using (UninterruptedLock.Enter(L)) return _shutdown; } }
        internal static bool HasTimer { get { using (UninterruptedLock.Enter(L)) return _timer != null; } }
        internal static bool WorkerRunning { get { using (UninterruptedLock.Enter(WorkGate)) return _quickThread != null || _slowThread != null || _detached != 0; } }
        internal static int Draining { get { using (UninterruptedLock.Enter(L)) return _draining; } }
        internal static bool Contains(SharedMemoryReaderTable table)
        {
            using (UninterruptedLock.Enter(L)) return Set.Exists(entry => ReferenceEquals(entry.Table, table));
        }
#endif
    }
}
#endif
