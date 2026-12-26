using System;
using System.Collections.Generic;

namespace LiteDB.Engine
{
    /// <summary>
    /// Marks failures of an enumerable that the caller passes in. It can read another database: damage in that one says
    /// nothing about this database, which only rolls the operation back. An I/O error stops the engine like any other,
    /// but never marks the file. An enumerable that queries this
    /// same engine has already stopped it when its own read failed.
    /// </summary>
    internal static class CallerItems
    {
        private const string FailureDataKey = "LiteDB.CallerItems.Failure";

        internal static bool Failed(Exception ex) => ex.Data[FailureDataKey] != null;

        internal static IEnumerable<T> Guard<T>(IEnumerable<T> items)
        {
            var enumerator = Open(items);

            try
            {
                while (TryRead(enumerator, out var item)) yield return item;
            }
            finally
            {
                Close(enumerator);
            }
        }

        private static IEnumerator<T> Open<T>(IEnumerable<T> items)
        {
            try
            {
                return items.GetEnumerator();
            }
            catch (Exception ex) when (Mark(ex))
            {
                throw;
            }
        }

        private static void Close(IDisposable enumerator)
        {
            try
            {
                enumerator.Dispose();
            }
            catch (Exception ex) when (Mark(ex))
            {
                throw;
            }
        }

        private static bool TryRead<T>(IEnumerator<T> enumerator, out T item)
        {
            try
            {
                var found = enumerator.MoveNext();
                item = found ? enumerator.Current : default;
                return found;
            }
            catch (Exception ex) when (Mark(ex))
            {
                throw;
            }
        }

        // Runs as an exception filter, so the exception passes with its own stack trace
        internal static bool Mark(Exception ex)
        {
            ex.Data[FailureDataKey] = true;
            return false;
        }
    }
}
