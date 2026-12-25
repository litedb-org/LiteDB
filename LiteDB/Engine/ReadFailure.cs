using System;

namespace LiteDB.Engine
{
    /// <summary>
    /// Tells a failure to read or decode the file from an error of the query that was reading, such as a condition that
    /// fails for one row. The type does not: a caller's stream or a damaged document can throw anything.
    /// </summary>
    internal static class ReadFailure
    {
        private const string DataKey = "LiteDB.ReadFailure";

        /// <summary>
        /// Exception filter for code that reads the file. Never true, so the exception goes on unchanged.
        /// </summary>
        internal static bool Mark(Exception ex)
        {
            ex.Data[DataKey] = true;

            return false;
        }

        internal static bool Is(Exception ex) => ex is OutOfMemoryException || ex.Data.Contains(DataKey);
    }
}
