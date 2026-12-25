using System;
using System.Collections.Generic;
using System.Linq;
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
        /// A close failed with <paramref name="errors"/>. With <paramref name="automatic"/> it was only the
        /// checkpoint a Shared call runs when it ends: the connection stays open, and event 6 reports it as it does
        /// for every other automatic checkpoint (#2821).
        /// </summary>
        /// <param name="settings">The settings of the engine that closed: its file name and its log.</param>
        /// <param name="errors">What the close steps threw.</param>
        /// <param name="automatic">See the summary.</param>
        /// <param name="checkpoint">The close checkpoint's own failure, if that is what failed.</param>
        internal static void Add(EngineSettings settings, IEnumerable<Exception> errors, Exception checkpoint = null, bool automatic = false)
        {
            var failures = Flatten(errors).Where(error => !(error is PageCacheInUseException)).ToList();
            if (failures.Count == 0) return;
            // Looked up now: once the locks are given back, another process may already use the log.
            var report = new Report(settings.Filename, failures, automatic, automatic ? null : LogState(settings, checkpoint != null));
            if (t_scopes == 0) report.Raise();
            else (t_waiting ?? (t_waiting = new List<Report>())).Add(report);
        }

        // A disk close collects its failures in nested AggregateExceptions.
        private static IEnumerable<Exception> Flatten(IEnumerable<Exception> errors) =>
            errors.SelectMany(error => error is AggregateException all ? Flatten(all.InnerExceptions) : new[] { error });

        private static string LogState(EngineSettings settings, bool checkpointFailed)
        {
            if (settings.LogIsVolatile) return checkpointFailed ? CloseFailedLog.Lost : CloseFailedLog.Empty;
            try { return settings.SharedLogIsEmpty() ? CloseFailedLog.Empty : CloseFailedLog.Kept; }
            catch (Exception) { return CloseFailedLog.Unknown; }
        }

        internal readonly struct Scope : IDisposable
        {
            private readonly bool _entered;

            internal Scope(bool entered) => _entered = entered;

            public void Dispose()
            {
                if (!_entered || --t_scopes != 0) return;
                var waiting = t_waiting;
                if (waiting == null) return;
                // A listener may close another database: its reports are its own.
                t_waiting = null;
                foreach (var report in waiting) report.Raise();
            }
        }

        private sealed class Report
        {
            private readonly string _filename;
            private readonly List<Exception> _failures;
            private readonly bool _automatic;
            private readonly string _log;

            internal Report(string filename, List<Exception> failures, bool automatic, string log)
            {
                _filename = filename;
                _failures = failures;
                _automatic = automatic;
                _log = log;
            }

            internal void Raise()
            {
                Reachability.Sometimes("maintenance:close-failure-reported");
                if (_automatic) SharedDiagnostics.CheckpointFailed(_filename, _failures[0]);
                else SharedDiagnostics.CloseFailure(_filename, _failures, _log);
                // Nobody else sees these failures any more: an interrupt among them goes back to its thread.
                foreach (var failure in _failures) UninterruptedLock.HandBack(failure);
            }
        }
    }

    /// <summary>The closed set of values of the last field of <see cref="SharedDiagnostics.CloseFailed"/>.</summary>
    internal static class CloseFailedLog
    {
        /// <summary>The log has content. It belongs to the data file, which may miss its commits; the next open recovers them.</summary>
        internal const string Kept = "kept";
        /// <summary>The log is empty or absent: the data file alone has every saved commit.</summary>
        internal const string Empty = "empty";
        /// <summary>The log was in memory only (a stream database without a log stream) and the checkpoint failed:
        /// what the data stream does not have yet is gone.</summary>
        internal const string Lost = "lost";
        /// <summary>The log could not be read.</summary>
        internal const string Unknown = "unknown";
    }
}
