using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace LiteDB.Engine
{
    /// <summary>
    /// Tells a failure to read or decode a file from an error of the query that was reading, such as a condition that
    /// fails for one row. The type does not: a caller's stream or a damaged document can throw anything.
    /// </summary>
    internal static class ReadFailure
    {
        private static readonly ConditionalWeakTable<Exception, object> _marked = new ConditionalWeakTable<Exception, object>();

        /// <summary>
        /// Exception filter for code that reads a file. Never true, so the exception goes on unchanged.
        /// </summary>
        internal static bool Mark(Exception ex)
        {
            _marked.GetValue(ex, _ => new object());

            return false;
        }

        internal static bool Is(Exception ex) => _marked.TryGetValue(ex, out _);

        /// <summary>
        /// Mark every exception of an index scan. It only follows nodes and compares keys, so none is an error of the query.
        /// </summary>
        internal static IEnumerable<IndexNode> MarkAll(IEnumerable<IndexNode> scan)
        {
            using var nodes = scan.GetEnumerator();

            while (true)
            {
                try
                {
                    if (!nodes.MoveNext()) yield break;
                }
                catch (Exception ex) when (Mark(ex)) { throw; }

                yield return nodes.Current;
            }
        }
    }
}
