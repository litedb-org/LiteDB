using System;
using System.Diagnostics;
using System.Threading;

namespace LiteDB.Engine
{
    /// <summary>
    /// How a writable open waits for the open readers of a 5.x log. A conversion replaces the log, so it
    /// cannot run beside a reader. Most readers are short: refusing at the first one seen would fail a
    /// write that a moment later succeeds. But the open holds the main mutex, and a reader can need it
    /// once more before it ends (a loop that reads a second result for each row of the first). So a Shared
    /// call does not wait in one piece: each open holds the mutex for a turn, is refused, gives everything
    /// back and, after a pause, starts again from the file as it is then. An open outside such a call
    /// (no <see cref="ConversionWait"/> in its settings) waits once, for the whole time.
    /// </summary>
    internal sealed class ConversionWait
    {
        /// <summary>From the first refusal of a call to its last, turns and pauses together.</summary>
        internal const int TOTAL_MILLISECONDS = 1000;

        /// <summary>How long this open may wait for readers, in milliseconds. 0 looks once.</summary>
        internal int Hold;

        /// <summary>This open was refused because of a reader, which may end; not because of another process.</summary>
        internal bool ReaderOpen;

        /// <summary>The TIMEOUT of the call is used up: do not open again.</summary>
        internal bool Exhausted;

        internal void Exhaust() => Exhausted = true;

        internal void Begin(int hold)
        {
            Hold = hold;
            ReaderOpen = Exhausted = false;
        }
    }

    /// <summary>
    /// The turns of one call. Most are short, because a loop with a read inside goes on only between them, and
    /// ends in one only if the turn comes after its last inner read. A longer one now and then, and the rest of
    /// the time at the end, are for longer reads on several threads, which overlap without a gap.
    /// </summary>
    internal struct ConversionTurns
    {
        internal const int SHORT_HOLD = 5;
        private const int LONG_HOLD = 50;
        private const int LONG_EVERY = 8;
        // What is left when the last turn starts, at most.
        private const int LAST_HOLD = 300;
        private const int MIN_PAUSE = 5;
        // Granted also when the time is up: one slow step of a reader between two turns (the first repeated
        // read of a two-file connection creates and syncs its coordination files) can use all of it.
        private const int MIN_TURNS = 4;
        private const int MAX_PAUSE = 50;

        // The next open of this thread belongs to its call. A leftover of a call that failed before
        // it opened again is a turn like any other.
        [ThreadStatic] private static int _next;
        [ThreadStatic] private static long _until;
        [ThreadStatic] private static long _began;

        private int _count;
        private int _pause;
        private long _deadline;

        /// <summary>How long the open that this thread starts now may wait.</summary>
        internal static int Take()
        {
            var hold = _next;
            _next = 0;
            _began = Stopwatch.GetTimestamp();
            // The call may have queued for the mutex since: many writers must not each add a long last turn.
            return (int)Math.Max(SHORT_HOLD, Math.Min(hold, -Since(_until)));
        }

        /// <summary>After a refusal: whether the call opens once more, after <see cref="Pause"/>.</summary>
        internal bool Next()
        {
            if (_count++ == 0)
                _deadline = Stopwatch.GetTimestamp() + (ConversionWait.TOTAL_MILLISECONDS - SHORT_HOLD) * Stopwatch.Frequency / 1000;
            // Opening a file with a long log takes time as well, and the readers wait for all of it.
            _pause = (int)Math.Max(MIN_PAUSE, Math.Min(MAX_PAUSE, Since(_began) / 2));
            if (TransactionWaitBudget.Remaining(TimeSpan.MaxValue).TotalMilliseconds <= _pause) return false;
            var left = -Since(_deadline) - _pause;
            if (left <= 0)
            {
                if (_count >= MIN_TURNS) return false;
                left = SHORT_HOLD;
            }
            _next = left <= LAST_HOLD ? (int)left : _count % LONG_EVERY == 0 ? LONG_HOLD : SHORT_HOLD;
            _until = _deadline;
            return true;
        }

        /// <summary>The caller holds no lock of the database.</summary>
        internal void Pause()
        {
            var pause = _pause;
            TransactionWaitBudget.Block(() => Thread.Sleep(pause));
        }

        private static long Since(long timestamp) => (Stopwatch.GetTimestamp() - timestamp) * 1000 / Stopwatch.Frequency;
    }
}
