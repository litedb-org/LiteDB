using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// Failures of a close (#3047). <c>Dispose</c> never throws them: every close step still runs, and what failed is
    /// raised as <see cref="SharedDiagnostics.CloseFailed"/>. A listener is application code, so it must not run under
    /// the locks a close holds. Whoever takes such a lock opens a <see cref="Defer"/> scope before it; the reports of
    /// this thread wait there until its outermost scope ends.
    /// </summary>
    internal static class CloseReports
    {
        [ThreadStatic] private static int t_scopes;
        [ThreadStatic] private static List<Report> t_waiting;

        /// <summary>Hold back this thread's reports until the scope ends, after the locks taken inside it.</summary>
        internal static Scope Defer()
        {
            t_scopes++;
            return new Scope(true);
        }

        /// <summary>
        /// A close failed with <paramref name="errors"/>. With <paramref name="automatic"/> a Shared call or open
        /// closed its own engine, and the connection stays open. If only the <paramref name="checkpoint"/> failed
        /// there, event 6 reports it as it does for every other automatic checkpoint (#2821).
        /// </summary>
        /// <param name="settings">The settings of the engine that closed: its file name and its log.</param>
        /// <param name="errors">What the close steps threw.</param>
        /// <param name="checkpoint">The checkpoint's own failure, if there is one.</param>
        /// <param name="automatic">See the summary.</param>
        /// <param name="volatileLogLeft">For a log in memory: it had content when it went with the engine.</param>
        internal static void Add(EngineSettings settings, IEnumerable<Exception> errors, Exception checkpoint = null,
            bool automatic = false, bool volatileLogLeft = false)
        {
            var failures = Flatten(errors);
            if (failures.Count == 0) return;
            automatic &= checkpoint != null && failures.All(Flatten(new[] { checkpoint }).Contains);
            // Looked up now: once the locks are given back, another process may already use the log.
            var report = new Report(settings.Filename, failures, automatic, automatic ? null : LogState(settings, volatileLogLeft));
            Raise(new List<Report> { report });
        }

        /// <summary>A failed close of this file is already waiting to be reported by this thread.</summary>
        internal static bool Waiting(string filename) => t_waiting?.Any(report => report.Closes(filename)) == true;

        /// <summary>
        /// The failures inside nested AggregateExceptions, as a disk close throws them, each once. A page cache that a
        /// running call still uses is none: that call releases it.
        /// </summary>
        internal static List<Exception> Flatten(IEnumerable<Exception> errors) =>
            errors.SelectMany(error => error is AggregateException all ? Flatten(all.InnerExceptions) : new List<Exception> { error })
                .Where(error => !(error is PageCacheInUseException)).Distinct().ToList();

        private static string LogState(EngineSettings settings, bool volatileLogLeft)
        {
            if (settings.LogIsVolatile) return volatileLogLeft ? CloseFailedLog.Lost : CloseFailedLog.Empty;
            try { return settings.SharedLogIsEmpty() ? CloseFailedLog.Empty : CloseFailedLog.Kept; }
            catch (Exception) { return CloseFailedLog.Unknown; }
        }

        /// <summary>Raise the reports, also those of another thread: now, or when this thread's outermost scope ends.</summary>
        internal static void Raise(List<Report> reports)
        {
            if (reports == null) return;
            if (t_scopes != 0)
            {
                if (t_waiting == null) t_waiting = reports;
                else t_waiting.AddRange(reports);
                return;
            }
            // An interrupt is the application's: a listener's first wait must neither end by it nor use it up.
            var interrupted = TakeInterrupt();
            foreach (var report in reports) interrupted |= report.Raise();
            if (interrupted) Thread.CurrentThread.Interrupt();
        }

        private static bool TakeInterrupt()
        {
            try
            {
                Thread.Sleep(1);
                return false;
            }
            catch (ThreadInterruptedException) { return true; }
        }

        internal readonly struct Scope : IDisposable
        {
            private readonly bool _entered;

            internal Scope(bool entered) => _entered = entered;

            public void Dispose() => Raise(this.Take());

            /// <summary>End the scope and hand out what waited, for another thread to raise. Null if nothing did.</summary>
            internal List<Report> Take()
            {
                if (!_entered || --t_scopes != 0) return null;
                var waiting = t_waiting;
                // A listener may close another database: its reports are its own.
                t_waiting = null;
                return waiting;
            }
        }

        internal sealed class Report
        {
            private readonly string _filename;
            private readonly List<Exception> _failures;
            private readonly bool _automatic;
            private readonly string _log;
            // Only the thread whose step an interrupt ended may get it back.
            private readonly Thread _thread = Thread.CurrentThread;

            internal Report(string filename, List<Exception> failures, bool automatic, string log)
            {
                _filename = filename;
                _failures = failures;
                _automatic = automatic;
                _log = log;
            }

            internal bool Closes(string filename) => !_automatic && _filename == filename;

            /// <summary>Tell the listeners. True if this thread has to get an interrupt back.</summary>
            internal bool Raise()
            {
                Reachability.Sometimes("maintenance:close-failure-reported");
                // Nobody else sees these failures any more, an interrupt among them neither.
                var interrupted = _thread == Thread.CurrentThread && _failures.Any(IsInterrupt);
                try
                {
                    if (_automatic) SharedDiagnostics.CheckpointFailed(_filename, _failures[0]);
                    else SharedDiagnostics.CloseFailure(_filename, _failures, _log);
                }
                // Diagnostics are best effort: Dispose must still not throw.
                catch (Exception error) { interrupted |= IsInterrupt(error); }
                return interrupted;
            }

            // An event source wraps what its listener threw.
            private static bool IsInterrupt(Exception error)
            {
                for (; error != null; error = error.InnerException)
                    if (error is ThreadInterruptedException) return true;
                return false;
            }
        }
    }

    /// <summary>The closed set of values of the last field of <see cref="SharedDiagnostics.CloseFailed"/>.</summary>
    internal static class CloseFailedLog
    {
        /// <summary>The log has content. It belongs to the data file, which may miss its commits; the next open recovers it.</summary>
        internal const string Kept = "kept";
        /// <summary>The log is empty or absent: nothing is missing in the data file for want of it.</summary>
        internal const string Empty = "empty";
        /// <summary>The log was in memory only (a stream database without a log stream) and still had content:
        /// what the data stream does not have yet is gone.</summary>
        internal const string Lost = "lost";
        /// <summary>The log could not be read.</summary>
        internal const string Unknown = "unknown";
    }
}
