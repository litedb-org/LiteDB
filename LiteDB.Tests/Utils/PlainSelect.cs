using System;
using System.Collections.Generic;

namespace LiteDB
{
    internal static class PlainSelect
    {
        /// <summary>
        /// Select for results of a value type that few tests use. Native AOT (.NET 8) compiles the iterators of
        /// Enumerable.Select for every combination of element and result types in the program: one more result
        /// type adds thousands of methods to LiteDB.AotTestHost, and above 16 MB of unwind data the .NET 8
        /// runtime on macOS nearly stops (docs/AOT.md).
        /// </summary>
        internal static IEnumerable<TResult> SelectPlain<T, TResult>(this IEnumerable<T> source, Func<T, TResult> selector)
        {
            foreach (var item in source) yield return selector(item);
        }
    }
}
