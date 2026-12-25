#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// Shared linger exclusive handoff (design v2.3 section 7): an operation that needs a database
    /// alone and was refused asks the processes that only linger on it to leave, and waits, bounded,
    /// for them. A process in use is never asked: the refusal stands at once, as before linger.
    /// <list type="bullet">
    /// <item>The request is a counter in the mapped file (<see cref="SharedMemoryLayout.ExclusiveSequence"/>);
    /// an idle participant leaves at its next tick once the counter moved (20 ms).</item>
    /// <item>Success is only ever the native operation succeeding; nothing is inferred from mapped words.</item>
    /// <item>A requester that is not a participant maps the coordination file only under shared DMS,
    /// taken under the bootstrap mutex, and only on a Ready authority (section 7.3): nobody can reset,
    /// resize, rekey or retire that map while it is held, and a Shared opener that arrives meanwhile
    /// attaches to it as to any live authority.</item>
    /// </list>
    /// </summary>
    internal static class SharedExclusiveRequest
    {
        /// <summary>The longest an exclusive operation waits for lingering peers (design Q2: a fixed 5 s).</summary>
#if DEBUG || TESTING
        internal static TimeSpan Deadline = TimeSpan.FromSeconds(5);
#else
        internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
#endif

        /// <summary>
        /// A live idle peer whose marker is this far in the past is frozen: its idle interval ended, or
        /// its drain started, more than this long ago (design 7.4 "overdue").
        /// </summary>
#if DEBUG || TESTING
        internal static long OverdueMilliseconds = 2000;
#else
        internal const long OverdueMilliseconds = 2000;
#endif

        /// <summary>
        /// After the last idle peer's slot is gone the operation can still be refused for a moment: a
        /// closing participant clears its slot and drops DMS before it releases native admission, and on
        /// Windows a byte-range lock outlives the close that released it (design 7.6, measured on hosted
        /// runners as WaitForNativeAdmission's elapsedMs; until then a fixed, unmeasured bound).
        /// </summary>
#if DEBUG || TESTING
        internal static TimeSpan ReleaseTail = DefaultReleaseTail;
#else
        internal static readonly TimeSpan ReleaseTail = DefaultReleaseTail;
#endif
        private static TimeSpan DefaultReleaseTail => TimeSpan.FromMilliseconds(DatabaseFileIdentity.Windows ? 1000 : 250);

        internal const int RetryMilliseconds = 5;

        /// <summary>A peer marker at most this old, and not in the future, on a slot that is no longer live: it just left.</summary>
        internal const long RecentlyLeftMilliseconds = 5000;

#if DEBUG || TESTING
        /// <summary>Test injector: "refused", "dms" (a requester that is not a participant holds the bootstrap
        /// mutex and shared DMS, before it looks at the map), "mapped" (a Ready map kept, bootstrap released), "requested"
        /// (after each increment), "tail" (each retry after the last idle peer left).</summary>
        internal static Action<string> ExclusiveRequestStage;
        /// <summary>Test observer: how the last request ended ("in-use", "no-idle-peer", "no-authority",
        /// "overdue", "timeout", "taken", "acquired"), its increments and its release tail.</summary>
        internal static volatile string LastOutcome;
        internal static int LastIncrements;
        internal static long LastTailMilliseconds = -1;
#endif

        /// <summary>
        /// A requester that is not a participant (Direct open, legacy-family Shared open, offline
        /// upgrade): run <paramref name="attempt"/>; when another process refuses it
        /// (<see cref="NativeAdmission.IsRefusedByAnotherProcess"/>), ask lingering peers to leave and
        /// retry until it succeeds or the request ends. The argument of <paramref name="attempt"/> says
        /// whether a lingering peer was asked. Any other exception passes through unchanged.
        /// </summary>
        internal static T Run<T>(EngineSettings settings, Func<bool, T> attempt)
        {
            ExceptionDispatchInfo refusal;
            try { return SharedParticipantRegistry.OpenAfterMove(() => attempt(false)); }
            catch (Exception error) when (NativeAdmission.IsRefusedByAnotherProcess(error)) { refusal = ExceptionDispatchInfo.Capture(error); }
            if (!SharedMemoryAuthority.IsPlatformQualified) refusal.Throw();
            // Without dynamic code on Unix (Native AOT, Mono full AOT) this process cannot take a Shared peer's
            // bootstrap mutex (named mutexes are process-local there), so it cannot map the peer's coordination
            // file safely (design 7.3) to ask a lingering peer to leave. The refusal stands, as before linger.
            if (!SharedMutexFactory.IsSupported)
            {
                Outcome("unsupported");
                throw Annotate(refusal.SourceException, "On Unix without dynamic code (Native AOT, Mono full AOT) a process that " +
                    "only lingers on this database in Shared mode is not asked to leave; retry once it closes (after its linger time). " + NativeAdmission.MovedFileHint);
            }
            Stage("refused");
            var clock = Stopwatch.StartNew();
            using (var view = SharedRequesterView.TryOpen(settings, clock))
            {
                if (view != null)
                {
                    Stage("mapped");
                    return Wait(view, attempt, refusal, clock);
                }
            }
            // No Ready authority to ask. A peer may have left between the refusal and the look: one
            // more try, then the refusal stands.
            Outcome("no-authority");
            Reachability.Sometimes("refusal:linger-exclusive-no-authority");
            try { return attempt(false); }
            catch (IOException error) when (NativeAdmission.IsRefusedByAnotherProcess(error)) { throw Annotate(error, NativeAdmission.MovedFileHint); }
        }

        /// <summary>
        /// A requester that is itself a participant (maintenance: Rebuild, upgrade, auto-rebuild): it is
        /// already mapped under shared DMS, so it skips the requester's own mapping (design 7.3, last line).
        /// </summary>
        internal static T RunAsParticipant<T>(SharedMemoryAuthority authority, Func<bool, T> attempt)
        {
            ExceptionDispatchInfo refusal;
            try { return attempt(false); }
            catch (Exception error) when (NativeAdmission.IsRefusedByAnotherProcess(error)) { refusal = ExceptionDispatchInfo.Capture(error); }
            Stage("refused");
            return Wait(new SharedExclusiveRequestView(authority.Map, authority.Header, authority.Locks.IsLive, authority.Slot), attempt, refusal, Stopwatch.StartNew());
        }

        private static T Wait<T>(SharedExclusiveRequestView view, Func<bool, T> attempt, ExceptionDispatchInfo refusal, Stopwatch clock)
        {
            var asked = false;
            var increments = 0;
            Stopwatch tail = null;
            while (true)
            {
                var scan = Scan(view);
                if (scan.InUse)
                {
                    // A peer is in use, or an opener in a lingering process won: today's refusal, at once.
                    Outcome("in-use", increments);
                    Reachability.Sometimes("refusal:linger-exclusive-peer-in-use");
                    refusal.Throw();
                }
                if (scan.IdleLive == 0)
                {
                    if (!asked && !scan.RecentlyLeft)
                    {
                        // Nobody lingers: the refusal comes from something this request cannot ask.
                        Outcome("no-idle-peer", increments);
                        refusal.Throw();
                    }
                    // The last idle peer is gone, or was leaving when we looked: its release can trail.
                    tail ??= Stopwatch.StartNew();
                    Stage("tail");
                    try
                    {
                        var acquired = attempt(true);
                        Outcome("acquired", increments, tail.ElapsedMilliseconds);
                        Reachability.Sometimes("situation:linger-exclusive-handoff");
                        return acquired;
                    }
                    catch (Exception error) when (NativeAdmission.IsRefusedByAnotherProcess(error)) { refusal = ExceptionDispatchInfo.Capture(error); }
                    if (tail.Elapsed >= ReleaseTail)
                    {
                        // Another owner got there first (another requester, a Direct opener).
                        Outcome("taken", increments, tail.ElapsedMilliseconds);
                        Reachability.Sometimes("refusal:linger-exclusive-taken");
                        refusal.Throw();
                    }
                    Thread.Sleep(RetryMilliseconds);
                    continue;
                }
                tail = null;
                if (scan.AllOverdue)
                {
                    Outcome("overdue", increments);
                    Reachability.Sometimes("refusal:linger-exclusive-overdue");
                    throw Annotate(refusal.SourceException, "A process that lingers on this database (process " + scan.Peer +
                        ") did not leave when asked: its idle interval or its close ended more than " + OverdueMilliseconds + " ms ago.");
                }
                if (clock.Elapsed >= Deadline)
                {
                    Outcome("timeout", increments);
                    Reachability.Sometimes("refusal:linger-exclusive-timeout");
                    throw Annotate(refusal.SourceException, "A process that lingers on this database (process " + scan.Peer +
                        ") did not leave within " + (long)Deadline.TotalMilliseconds + " ms of being asked.");
                }
                // Every live peer only lingers: ask (again), give it a moment, retry.
                asked = true;
                view.Map.Increment(SharedMemoryLayout.ExclusiveSequence);
                increments++;
                Stage("requested");
                Thread.Sleep(RetryMilliseconds);
                try
                {
                    var acquired = attempt(true);
                    Outcome("acquired", increments);
                    Reachability.Sometimes("situation:linger-exclusive-handoff");
                    return acquired;
                }
                catch (Exception error) when (NativeAdmission.IsRefusedByAnotherProcess(error)) { refusal = ExceptionDispatchInfo.Capture(error); }
            }
        }

        internal struct ScanResult
        {
            internal bool InUse, AllOverdue, RecentlyLeft;
            internal int IdleLive;
            internal long Peer;
        }

        // Ready blocks whose liveness byte is held (review r-linger-s3a F7: a marker outlives its slot,
        // so it is trusted only there). A build without linger never writes the marker: in use.
        internal static ScanResult Scan(SharedExclusiveRequestView view)
        {
            var result = new ScanResult { AllOverdue = true };
            var now = SharedIdleTicker.Now;
            for (var slot = 0; slot < view.Header.Processes; slot++)
            {
                if (slot == view.OwnSlot) continue;
                var block = SharedMemoryLayout.Blocks + (long)slot * view.Header.Stride;
                var marker = view.Map.Load(block + SharedMemoryLayout.IdleUntil);
                if (view.Map.Load(block) != 1 || !view.IsLive(slot))
                {
                    // A leaver's marker is its drain start, never in the future. A future value is a peer
                    // that died while idle, or another boot's clock in a reused map: not a recent leaver.
                    if (marker != 0 && marker <= now && marker > now - RecentlyLeftMilliseconds) result.RecentlyLeft = true;
                    continue;
                }
                if (marker == 0)
                {
                    result.InUse = true;
                    return result;
                }
                result.IdleLive++;
                result.Peer = view.Map.Load(block + 48);
                if (marker + OverdueMilliseconds >= now) result.AllOverdue = false;
            }
            if (result.IdleLive == 0) result.AllOverdue = false;
            return result;
        }

        // The same exception type as the refusal, with one sentence about the lingering peer.
        private static Exception Annotate(Exception refusal, string sentence)
        {
            Exception annotated;
            if (refusal.GetType() == typeof(IOException)) annotated = new IOException(refusal.Message + " " + sentence, refusal);
            else if (refusal.GetType() == typeof(InvalidOperationException)) annotated = new InvalidOperationException(refusal.Message + " " + sentence, refusal);
            else return refusal;
            annotated.HResult = refusal.HResult;
            NativeAdmission.MarkRefusedByAnotherProcess(annotated);
            return annotated;
        }

        [Conditional("DEBUG"), Conditional("TESTING")]
        private static void Outcome(string outcome, int increments = 0, long tail = -1)
        {
#if DEBUG || TESTING
            LastIncrements = increments;
            LastTailMilliseconds = tail;
            LastOutcome = outcome;
#endif
        }

        [Conditional("DEBUG"), Conditional("TESTING")]
        internal static void Stage(string stage)
        {
#if DEBUG || TESTING
            if (ExclusiveRequestStage == null) return;
            Reachability.FaultPoint("ExclusiveRequestStage");
            ExclusiveRequestStage(stage);
#endif
        }

        /// <summary>The requester's wait for the bootstrap mutex: the timed helper, which polls where named mutexes are file locks.</summary>
        internal static bool WaitForBootstrap(Mutex bootstrap, TimeSpan wait) => SharedNamedMutexWait.WaitOne(bootstrap, wait);
    }
}
#endif
