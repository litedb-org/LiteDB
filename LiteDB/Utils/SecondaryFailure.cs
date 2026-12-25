using System;
using System.Collections;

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

        // One exception object can reach several threads (the failure that stopped an engine).
        private static readonly object _gate = new object();

        /// <summary>
        /// Attach <paramref name="secondary"/> to <paramref name="primary"/>. Never throws: an exception type of
        /// the caller can refuse data, and .NET Framework takes only serializable values, which a LiteException
        /// is not; its text is attached there.
        /// </summary>
        internal static void Attach(this Exception primary, string key, Exception secondary)
        {
            if (ReferenceEquals(primary, secondary)) return;
            if (!TrySet(primary, key, secondary)) TrySet(primary, key, secondary.ToString());
        }

        /// <summary>Whether <see cref="Attach"/> attached <paramref name="secondary"/> under this key.</summary>
        internal static bool Carries(this Exception primary, string key, Exception secondary)
        {
            try
            {
                object value;
                using (UninterruptedLock.Enter(_gate)) value = primary.Data?[key];
                return ReferenceEquals(value, secondary) || value is string text && text == secondary.ToString();
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TrySet(Exception primary, string key, object value)
        {
            try
            {
                IDictionary data = primary.Data;
                if (data == null) return true;
                using (UninterruptedLock.Enter(_gate)) data[key] = value;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
