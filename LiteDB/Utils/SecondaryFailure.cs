using System;
using System.Collections;
using System.Collections.Generic;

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
        /// <paramref name="source"/>, which can be a query, is attached to it under <paramref name="key"/> then.
        /// </summary>
        internal static void Consume<T>(this IEnumerable<T> source, string key, Action<T> each)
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
                catch (Exception cleanup) when (failure != null) { failure.Attach(key, cleanup); }
            }
        }

        /// <summary>
        /// The results of a query, each through <paramref name="map"/>. The reader does not see that this failed, so
        /// the failure of its end is attached here.
        /// </summary>
        internal static IEnumerable<T> ReadAll<T>(Func<IBsonDataReader> open, Func<BsonValue, T> map)
        {
            var reader = open();
            Exception failure = null;
            try
            {
                while (true)
                {
                    T item;
                    try
                    {
                        if (!reader.Read()) break;
                        item = map(reader.Current);
                    }
                    catch (Exception error)
                    {
                        failure = error;
                        throw;
                    }
                    yield return item;
                }
            }
            finally
            {
                try { reader.Dispose(); }
                catch (Exception cleanup) when (failure != null) { failure.Attach(QueryRelease, cleanup); }
            }
        }

        /// <summary>
        /// Attach <paramref name="secondary"/> to <paramref name="primary"/>. Never throws: an exception type of
        /// the caller can refuse data, and .NET Framework takes only serializable values, which a LiteException
        /// is not; its text is attached there. An interrupt that ended the cleanup is given back to the thread.
        /// </summary>
        internal static void Attach(this Exception primary, string key, Exception secondary)
        {
            if (ReferenceEquals(primary, secondary)) return;
            UninterruptedLock.HandBack(secondary);
            if (!TrySet(primary, key, () => secondary)) TrySet(primary, key, secondary.ToString);
        }

        /// <summary>Whether <see cref="Attach"/> attached <paramref name="secondary"/> under this key.</summary>
        internal static bool Carries(this Exception primary, string key, Exception secondary)
        {
            try
            {
                var data = primary.Data;
                if (data == null) return false;
                object value;
                using (UninterruptedLock.Enter(data)) value = data[key];
                // Its text starts with the type and the message; the stack trace changes when it is thrown again.
                return ReferenceEquals(value, secondary) ||
                    value is string text && text.StartsWith(secondary.GetType() + ": " + secondary.Message, StringComparison.Ordinal);
            }
            catch (Exception)
            {
                return false;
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
