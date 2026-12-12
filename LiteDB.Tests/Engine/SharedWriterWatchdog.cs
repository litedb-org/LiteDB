using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Engine;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Runs an action on a second thread while the calling thread, which may own a Shared
    /// connection's writer ownership, stays alive. The worker fails as stuck once it completes no
    /// step for the stall window. Only a step the worker itself marks after finishing real work
    /// renews the window (docs/rules/validation.md); ownership events of the watched connections
    /// (core opened, closing, closed, native mutex released) are recorded in the timeline but never
    /// renew it. A slow runner that keeps completing steps may exceed one window; an overall cap
    /// still bounds it. On a stall it captures who holds the writer, the worker's state and stacks,
    /// and the timeline, before the owner is disposed.
    /// </summary>
    internal sealed class SharedWriterWatchdog
    {
        internal static readonly TimeSpan StallWindow = TimeSpan.FromSeconds(3);
        internal static readonly TimeSpan SafetyCap = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);
        private static readonly TimeSpan DisposeJoin = TimeSpan.FromSeconds(5);
        private const int MaxTimeline = 200;

        private readonly object _sync = new object();
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        // Real time, or a self-test's ManualClock: then time passes only when the test advances it.
        private Func<TimeSpan> _now;
        private readonly List<KeyValuePair<string, SharedEngine>> _watched = new List<KeyValuePair<string, SharedEngine>>();
        private readonly List<string> _timeline = new List<string>();
        private TimeSpan _lastProgress;
        private string _lastLabel = "start";
        private Thread _worker;
        private int _workerOsId;
        private TimeSpan _stallWindow;
        private TimeSpan _safetyCap;
        // The first deadline a renewal or the worker's completion found already expired. Polls are
        // periodic, so a step or completion just after expiry would otherwise hide it; it stays set.
        private string _expired;

        internal sealed class Outcome
        {
            public bool Completed;
            public bool EndedAfterDispose;
            public Exception Error;
            public TimeSpan Elapsed;
            public TimeSpan LongestGap;
            /// <summary>Empty when the worker completed; otherwise the stall evidence.</summary>
            public string Evidence = "";
            /// <summary>
            /// The worker and, after a stall, the owner's dispose thread. Either can still run after
            /// Run returns; a test joins them before removing the database's directory.
            /// </summary>
            public Thread Worker, Disposer;
        }

        private SharedWriterWatchdog(LiteDatabase owner)
        {
            _now = () => _stopwatch.Elapsed;
            this.Watch(owner, "owner");
        }

        private TimeSpan Now => _now();

        /// <summary>Worker: a step of the action completed. Only the worker's own steps renew the window.</summary>
        public void Step(string name) => this.Record("step " + name, renew: ReferenceEquals(Thread.CurrentThread, _worker));

        /// <summary>Report on <paramref name="db"/> too, and record its ownership events in the timeline.</summary>
        public void Watch(LiteDatabase db, string label)
        {
            var engine = Field<ILiteEngine>(db, "_engine") as SharedEngine;
            if (engine == null) return;
            lock (_sync) _watched.Add(new KeyValuePair<string, SharedEngine>(label, engine));
        }

        internal static Outcome Run(LiteDatabase owner, Action<SharedWriterWatchdog> action) =>
            Run(owner, action, StallWindow, SafetyCap);

        internal static Outcome Run(LiteDatabase owner, Action<SharedWriterWatchdog> action, TimeSpan stallWindow, TimeSpan safetyCap) =>
            Run(owner, action, stallWindow, safetyCap, Poll);

        /// <param name="clock">For the watchdog's own tests: measure the window and the cap on this clock
        /// instead of real time. Polls still run every <paramref name="poll"/> of real time, and the run
        /// also ends at the clock's <see cref="ManualClock.RealTimeLimit"/>, so a worker that blocks
        /// before it advances the clock still yields evidence and the bounded dispose.</param>
        internal static Outcome Run(LiteDatabase owner, Action<SharedWriterWatchdog> action, TimeSpan stallWindow, TimeSpan safetyCap, TimeSpan poll,
            ManualClock clock = null)
        {
            var watchdog = new SharedWriterWatchdog(owner) { _stallWindow = stallWindow, _safetyCap = safetyCap };
            if (clock != null) watchdog._now = () => clock.Now;
            var outcome = new Outcome();
            Action<SharedEngine, LiteEngine, string> stage = watchdog.OnStage;
            Action<Mutex> releasing = watchdog.OnReleasing;
            SharedOwnershipEvents.CoreStage += stage;
            SharedOwnershipEvents.Releasing += releasing;
            try
            {
                var thread = watchdog._worker = new Thread(() =>
                {
                    if (IsWindows) watchdog._workerOsId = (int)GetCurrentThreadId();
                    try { action(watchdog); }
                    catch (Exception ex) { outcome.Error = ex; }
                    finally { watchdog.CheckDeadlines("the worker's completion"); }
                }) { IsBackground = true, Name = "SharedWriterWatchdog worker" };
                outcome.Worker = thread;
                thread.Start();
                string verdict = null;
                while (!thread.Join(poll))
                {
                    var now = watchdog.Now;
                    TimeSpan gap;
                    string expired;
                    lock (watchdog._sync)
                    {
                        gap = now - watchdog._lastProgress;
                        expired = watchdog._expired;
                    }
                    if (gap > outcome.LongestGap) outcome.LongestGap = gap;
                    // A deadline that a late step latched between polls ends the run with its own reason.
                    if (expired != null) verdict = expired;
                    else if (gap >= stallWindow) verdict = $"no progress for {gap.TotalMilliseconds:F0} ms (stall window {stallWindow.TotalMilliseconds:F0} ms)";
                    else if (now >= safetyCap) verdict = $"overall cap {safetyCap.TotalSeconds:F0} s reached while progressing";
                    else if (clock != null && watchdog._stopwatch.Elapsed >= clock.RealTimeLimit)
                        verdict = $"real-time limit {clock.RealTimeLimit.TotalMilliseconds:F0} ms of a manual-clock run reached; the clock stands at {now.TotalMilliseconds:F0} ms";
                    if (verdict != null) break;
                }
                lock (watchdog._sync) verdict = verdict ?? watchdog._expired;
                outcome.Completed = verdict == null;
                outcome.Elapsed = watchdog.Now;
                if (outcome.Completed) return outcome;

                var evidence = new StringBuilder();
                evidence.AppendLine().AppendLine($"Watchdog: {verdict}, elapsed {outcome.Elapsed.TotalMilliseconds:F0} ms.");
                watchdog.Describe(evidence);
                // End the owner's ownership (as the test did before) so the worker can return. A worker
                // stalled inside the connection's locked section would block Dispose without bound, so
                // dispose on a helper thread: the evidence is returned either way.
                Exception disposeError = null;
                var disposer = new Thread(() =>
                {
                    try { owner.Dispose(); }
                    catch (Exception ex) { disposeError = ex; }
                }) { IsBackground = true, Name = "SharedWriterWatchdog owner dispose" };
                outcome.Disposer = disposer;
                disposer.Start();
                var disposed = disposer.Join(DisposeJoin);
                outcome.EndedAfterDispose = disposed && thread.Join(DisposeJoin);
                if (!disposed)
                    evidence.AppendLine($"Owner dispose did not return within {DisposeJoin.TotalSeconds:F0} s; its stack: " +
                        SharedWriterDiagnostics.StackOf(disposer));
                else if (disposeError != null)
                    evidence.AppendLine($"Owner dispose failed: {disposeError.GetType().Name}: {disposeError.Message}");
                evidence.AppendLine($"After disposing the owner: worker {(outcome.EndedAfterDispose ? "ended" : "still running")}" +
                    $" at {watchdog.Now.TotalMilliseconds:F0} ms; error: {outcome.Error?.GetType().Name ?? "none"} {outcome.Error?.Message}");
                if (!outcome.EndedAfterDispose) watchdog.Describe(evidence);
                outcome.Evidence = evidence.ToString().Replace('{', '(').Replace('}', ')');
                return outcome;
            }
            finally
            {
                SharedOwnershipEvents.CoreStage -= stage;
                SharedOwnershipEvents.Releasing -= releasing;
            }
        }

        private void OnStage(SharedEngine connection, LiteEngine core, string stage)
        {
            var label = this.LabelOf(connection);
            if (label != null) this.Record(label + " core " + stage, renew: false);
        }

        private void OnReleasing(Mutex mutex)
        {
            string label = null;
            lock (_sync)
            {
                foreach (var watched in _watched)
                    if (ReferenceEquals(watched.Value.MutexOwner.Mutex, mutex)) label = watched.Key;
            }
            if (label != null) this.Record(label + " released native mutex", renew: false);
        }

        private string LabelOf(SharedEngine connection)
        {
            lock (_sync) return _watched.FirstOrDefault(x => ReferenceEquals(x.Value, connection)).Key;
        }

        /// <summary>Latch an expired stall window or cap at this moment.</summary>
        private void CheckDeadlines(string moment)
        {
            lock (_sync)
            {
                var now = this.Now;
                var gap = now - _lastProgress;
                if (_expired != null) return;
                if (gap >= _stallWindow)
                    _expired = $"no progress for {gap.TotalMilliseconds:F0} ms before {moment} (stall window {_stallWindow.TotalMilliseconds:F0} ms)";
                else if (now >= _safetyCap)
                    _expired = $"overall cap {_safetyCap.TotalSeconds:F0} s reached by {moment}";
            }
        }

        private void Record(string label, bool renew)
        {
            lock (_sync)
            {
                var now = this.Now;
                if (renew)
                {
                    this.CheckDeadlines($"step '{label}'");
                    _lastProgress = now;
                    _lastLabel = label;
                }
                if (_timeline.Count < MaxTimeline)
                    _timeline.Add($"+{now.TotalMilliseconds:F0} ms [T{Environment.CurrentManagedThreadId}] {label}");
            }
        }

        private void Describe(StringBuilder text)
        {
            List<KeyValuePair<string, SharedEngine>> watched;
            lock (_sync)
            {
                text.AppendLine($"Last completed step at {_lastProgress.TotalMilliseconds:F0} ms: {_lastLabel}. Timeline:");
                foreach (var line in _timeline) text.AppendLine("  " + line);
                watched = _watched.ToList();
            }
            text.AppendLine($"Worker T{_worker.ManagedThreadId}: alive={_worker.IsAlive}, managed state={_worker.ThreadState}, {SharedWriterDiagnostics.NativeThread(_workerOsId)}");
            text.AppendLine($"Process: {SharedWriterDiagnostics.Process()}");
            foreach (var connection in watched) SharedWriterDiagnostics.Connection(text, connection.Key, connection.Value);
            text.AppendLine("Worker stack: " + SharedWriterDiagnostics.StackOf(_worker));
        }

        internal static T Field<T>(object value, string name)
        {
            for (var type = value.GetType(); type != null; type = type.BaseType)
            {
                var field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (field != null) return (T)field.GetValue(value);
            }
            throw new MissingFieldException(value.GetType().Name, name);
        }

        internal static bool IsWindows => Environment.OSVersion.Platform == PlatformID.Win32NT;

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();
    }

    /// <summary>
    /// Time for the watchdog's own tests that passes only when the test advances it. A test then
    /// moves time past a window at a chosen event (after an insert, once the worker waits) and does
    /// not depend on how long that work takes on a loaded runner.
    /// </summary>
    internal sealed class ManualClock
    {
        private long _ticks;

        /// <param name="realTimeLimit">Real time after which the run ends anyway; 60 s by default.</param>
        public ManualClock(TimeSpan? realTimeLimit = null) => this.RealTimeLimit = realTimeLimit ?? TimeSpan.FromSeconds(60);

        /// <summary>Emergency bound on real time, independent of this clock: ends a run whose worker
        /// blocked before it advanced the clock to a deadline.</summary>
        public TimeSpan RealTimeLimit { get; }

        public TimeSpan Now => TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }
}
