using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;

namespace LiteDB.Utils
{
    /// <summary>
    /// A cleanup that fails after a first failure. The first one is what the caller has to know, so it is the
    /// one that is thrown, and it carries the other in <see cref="Exception.Data"/> (#2803).
    /// </summary>
    internal static class SecondaryFailure
    {
        /// <summary>The rollback of a failed statement or commit, or of a transaction that ended with the call.</summary>
        internal const string StatementRollback = "LiteDB.StatementRollback";

        /// <summary>The statement's own error, when the failure of an earlier commit it depends on is thrown instead.</summary>
        internal const string StatementError = "LiteDB.StatementError";

        /// <summary>The end of a Shared connection's ownership, after an operation that failed.</summary>
        internal const string SharedRelease = "LiteDB.SharedRelease";

        /// <summary>The end of a query that failed.</summary>
        internal const string QueryRelease = "LiteDB.QueryRelease";

        /// <summary>The end of a checkpoint that failed.</summary>
        internal const string CheckpointRelease = "LiteDB.CheckpointRelease";

        /// <summary>The close of the file that a failed SELECT INTO wrote.</summary>
        internal const string OutputFile = "LiteDB.OutputFile";

        /// <summary>The end of the caller's documents, after a statement that failed on one of them.</summary>
        internal const string InputRelease = "LiteDB.InputRelease";

        /// <summary>
        /// A foreach whose <paramref name="each"/> is what the caller hears of when it fails: the end of
        /// <paramref name="source"/>, which can be a query, is attached to it under <paramref name="key"/> then, and
        /// <paramref name="attached"/> is told of both.
        /// </summary>
        internal static void Consume<T>(this IEnumerable<T> source, string key, Action<T> each, Action<Exception, Exception> attached = null)
        {
            var items = source.GetEnumerator();
            Exception failure = null;
            try
            {
                while (items.MoveNext()) each(items.Current);
            }
            catch (Exception error)
            {
                failure = error;
                throw;
            }
            finally
            {
                try { items.Dispose(); }
                catch (Exception cleanup) when (failure != null)
                {
                    failure.Attach(key, cleanup);
                    attached?.Invoke(failure, cleanup);
                }
            }
        }

        /// <summary>
        /// Attach <paramref name="secondary"/> to <paramref name="primary"/>. Never throws: an exception type of
        /// the caller can refuse data, and .NET Framework takes only serializable values, which a LiteException
        /// is not; its text is attached there. An interrupt that ended the cleanup is given back to the thread.
        /// What is attached already stays, and carries a second one: the first failed cleanup mostly explains the others.
        /// </summary>
        internal static void Attach(this Exception primary, string key, Exception secondary)
        {
            if (ReferenceEquals(primary, secondary)) return;
            UninterruptedLock.HandBack(secondary);
            var earlier = Get(primary, key);
            if (earlier == null)
            {
                if (!TrySet(primary, key, () => secondary)) TrySet(primary, key, secondary.ToString);
            }
            // Not further: every call on a stopped engine throws the same object.
            else if (earlier is Exception other && !ReferenceEquals(other, secondary) && Get(other, key) == null)
            {
                if (!TrySet(other, key, () => secondary)) TrySet(other, key, secondary.ToString);
            }
        }

        /// <summary>As <see cref="Attach"/>, in place of what is attached under this key: a list of errors that grew.</summary>
        internal static void Replace(this Exception primary, string key, Exception secondary)
        {
            if (!TrySet(primary, key, () => secondary)) TrySet(primary, key, secondary.ToString);
        }

        /// <summary>
        /// The first error of several cleanups that all run: <paramref name="first"/> with <paramref name="next"/> attached,
        /// or <paramref name="next"/> when nothing had failed.
        /// </summary>
        internal static Exception Then(this Exception first, string key, Exception next)
        {
            if (first == null) return next;
            first.Attach(key, next);
            return first;
        }

        /// <summary>
        /// Exception filter that only keeps the error for a finally block. A catch block that throws it again would hold
        /// the stack of each throw, and a refusal for lack of stack leaves room for one, see NestingGuard.
        /// </summary>
        internal static bool Note(this Exception error, out Exception failure)
        {
            failure = error;
            return false;
        }

        /// <summary>Throw what a cleanup found, with its own stack trace, unless nothing failed.</summary>
        internal static void Rethrow(this Exception error)
        {
            if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
        }

        /// <summary>Whether <see cref="Attach"/> attached <paramref name="secondary"/> under this key.</summary>
        internal static bool Carries(this Exception primary, string key, Exception secondary)
        {
            var value = Get(primary, key);
            return Is(value, secondary) || value is Exception other && Is(Get(other, key), secondary);
        }

        // Its text starts with the type and the message; the stack trace changes when it is thrown again.
        private static bool Is(object value, Exception error) => ReferenceEquals(value, error) ||
            value is string text && text.StartsWith(error.GetType() + ": " + error.Message, StringComparison.Ordinal);

        private static object Get(Exception primary, string key)
        {
            try
            {
                var data = primary.Data;
                if (data == null) return null;
                using (UninterruptedLock.Enter(data)) return data[key];
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool TrySet(Exception primary, string key, Func<object> value)
        {
            try
            {
                IDictionary data = primary.Data;
                if (data == null) return true;
                var attached = value();
                // One exception object can reach several threads (the failure that stopped an engine).
                using (UninterruptedLock.Enter(data)) data[key] = attached;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
