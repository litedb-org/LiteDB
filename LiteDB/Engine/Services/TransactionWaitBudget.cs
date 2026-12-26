using System;
using System.Diagnostics;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    // One sampled TIMEOUT per synchronous call. Only blocking admission/lock time
    // consumes it; user callbacks, I/O and commit durability are not timed out.
    // A budget belongs to one database: a nested call joins the budget of the calls around it on the same
    // database (also through another connection), and never that of a call on another one.
    internal sealed class TransactionWaitBudget : IDisposable
    {
        [ThreadStatic] private static TransactionWaitBudget _current;
        private TransactionWaitBudget _previous;
        private TransactionWaitBudget _budget;
        private object _database;
        private TimeSpan _timeout;
        private TimeSpan _spent;

        /// <param name="timeout">The TIMEOUT that the call has.</param>
        /// <param name="database">Names the database, by value. Null for a part of the call that opened the
        /// innermost budget.</param>
        /// <param name="isolated">The scope has its own budget instead of joining the caller's: a bound that
        /// must hold whatever the calling thread is doing (Shared linger's tenure reacquisition in Dispose).</param>
        internal TransactionWaitBudget(TimeSpan timeout, object database = null, bool isolated = false) =>
            this.Begin(timeout, database, isolated);

        private TransactionWaitBudget() { }

        /// <summary>
        /// A budget whose owner calls <see cref="Begin"/> for each operation instead of allocating
        /// one. Only for an owner whose operations never nest in themselves (one transaction
        /// handle's calls, which refuse overlap and reentry), so the instance is on the thread's
        /// budget chain at most once.
        /// </summary>
        internal static TransactionWaitBudget Reusable() => new TransactionWaitBudget();

        /// <summary>Start a fresh operation budget on this thread; dispose to end it.</summary>
        internal TransactionWaitBudget Begin(TimeSpan timeout, object database, bool isolated = false)
        {
            _previous = _current;
            _database = database ?? _previous?._database;
            _budget = isolated ? this : Find(database)?._budget ?? this;
            _timeout = timeout;
            _spent = TimeSpan.Zero;
            _current = this;
            return this;
        }

        // A budget without a database (a test's own) counts for every one.
        private static TransactionWaitBudget Find(object database)
        {
            var scope = _current;
            while (scope != null && database != null && scope._database != null && !scope._database.Equals(database))
                scope = scope._previous;
            return scope;
        }

        /// <summary>
        /// Until it is disposed, the waits of this thread are for <paramref name="database"/>: they use the
        /// budget of the innermost call on it, or none when the calls around are on other databases.
        /// </summary>
        internal static DatabaseScope Of(object database) => new DatabaseScope(database);

        internal readonly struct DatabaseScope : IDisposable
        {
            private readonly TransactionWaitBudget _outer;
            internal DatabaseScope(object database)
            {
                _outer = _current;
                if (_outer != null) _current = Find(database);
            }
            public void Dispose() { if (_outer != null) _current = _outer; }
        }

        internal static TimeSpan Timeout(TimeSpan fallback) => _current?._budget._timeout ?? fallback;

        internal static TimeSpan Remaining(TimeSpan fallback)
        {
            var budget = _current?._budget;
            if (budget == null) return fallback;
            var remaining = budget._timeout - budget._spent;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        /// <summary>As <see cref="Remaining(TimeSpan)"/>, for a call that learned of a shorter <paramref name="timeout"/>.</summary>
        internal static TimeSpan Remaining(TimeSpan fallback, TimeSpan timeout)
        {
            var budget = _current?._budget;
            if (budget == null) return fallback < timeout ? fallback : timeout;
            var remaining = (budget._timeout < timeout ? budget._timeout : timeout) - budget._spent;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

#if DEBUG || TESTING
        /// <summary>Tests: time that a call spent waiting.</summary>
        internal static void Charge(TimeSpan spent) => _current._budget._spent += spent;
#endif

        internal static void Wait(object gate, TimeSpan remaining)
        {
            var budget = _current?._budget;
            var started = Stopwatch.GetTimestamp();
            try
            {
                TransactionBeginScope.Check();
                if (TransactionBeginScope.Token.CanBeCanceled && remaining > TimeSpan.FromMilliseconds(20))
                    remaining = TimeSpan.FromMilliseconds(20);
                UninterruptedLock.WaitOn(gate, remaining);
                TransactionBeginScope.Check();
            }
            finally
            {
                if (budget != null)
                    budget._spent += TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - started) / (double)Stopwatch.Frequency);
            }
        }

        internal static void Wait(ManualResetEventSlim ready, TimeSpan remaining)
        {
            var budget = _current?._budget;
            var started = Stopwatch.GetTimestamp();
            try
            {
                TransactionBeginScope.Check();
                if (TransactionBeginScope.Token.CanBeCanceled && remaining > TimeSpan.FromMilliseconds(20))
                    remaining = TimeSpan.FromMilliseconds(20);
                var interval = remaining;
                // Slim-event TimeSpan waits truncate fractional milliseconds. A zero-ms
                // poll can spend no measurable budget and spin until a later local cap.
                // Round blocking intervals up and recheck the monotonic deadline on timeout.
                while (remaining > TimeSpan.Zero &&
                    !ready.Wait(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds))))
                {
                    TransactionBeginScope.Check();
                    remaining = interval - TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - started) / (double)Stopwatch.Frequency);
                }
                TransactionBeginScope.Check();
            }
            finally
            {
                if (budget != null)
                    budget._spent += TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - started) / (double)Stopwatch.Frequency);
            }
        }

        internal static void EnterSharedOwner(SemaphoreSlim gate, TimeSpan poll, Action checkExitedOwner)
        {
            while (true)
            {
                TransactionBeginScope.Check();
                var remaining = Remaining(TimeSpan.FromDays(20));
                var acquired = false;
                Block(() => acquired = gate.Wait(remaining < poll ? remaining : poll));
                if (acquired) return;
                if (remaining <= TimeSpan.Zero)
                    throw LiteException.LockTimeout("Shared local owner", Timeout(TimeSpan.FromSeconds(60)));
                checkExitedOwner();
            }
        }

        internal static void Clamp(TimeSpan timeout)
        {
            var budget = _current?._budget;
            if (budget != null && timeout < budget._timeout) budget._timeout = timeout;
        }

        internal static void Block(Action wait)
        {
            var budget = _current?._budget;
            var started = Stopwatch.GetTimestamp();
            try { TransactionBeginScope.Check(); wait(); }
            finally
            {
                if (budget != null)
                    budget._spent += TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - started) / (double)Stopwatch.Frequency);
            }
        }

        public void Dispose()
        {
            _current = _previous;
            _previous = null;
            _budget = null;
            _database = null;
        }
    }

    internal sealed class TransactionWaitRefusedException : InvalidOperationException
    {
        internal object RequestOwner { get; }
        internal TransactionWaitRefusedException(object owner) : base("Cannot wait for a transaction executing on this callback thread.") { RequestOwner = owner; }
    }
}
