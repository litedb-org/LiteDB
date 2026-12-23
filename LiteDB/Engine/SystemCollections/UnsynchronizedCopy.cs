using System;
using System.Collections.Generic;

namespace LiteDB.Engine
{
    /// <summary>
    /// Copies a collection that its owner thread may be changing at the same time, without making
    /// the owner pay for a lock. Only for diagnostics (<c>$transactions</c>, <c>$snapshots</c>):
    /// the copy may miss or repeat an item that was added, moved or removed meanwhile.
    /// </summary>
    internal static class UnsynchronizedCopy
    {
        internal const int Attempts = 10;

        /// <summary>
        /// <see cref="ICollection{T}.CopyTo"/> of a list or a dictionary's values checks no version,
        /// so a change does not fail it, unless the collection outgrows the array meanwhile. That
        /// gets a new, bounded attempt; the last failure reaches the caller.
        /// </summary>
        public static List<T> Of<T>(ICollection<T> source) where T : class
        {
            for (var attempt = 1; ; attempt++)
            {
                // A dictionary that is being cleared reports -1 for a moment if it had removed entries.
                var count = Math.Max(0, source.Count);
                var items = new T[count + count / 4 + 4];

                try
                {
                    source.CopyTo(items, 0);
                }
                // With weak memory ordering (ARM64) the first entry's count can be visible before its array: null.
                catch (Exception ex) when (attempt < Attempts &&
                    (ex is ArgumentException || ex is IndexOutOfRangeException || ex is NullReferenceException))
                {
                    continue;
                }

                // Unused space, and slots the owner was filling or clearing.
                var copy = new List<T>(count);
                foreach (var item in items)
                {
                    if (item != null) copy.Add(item);
                }
                return copy;
            }
        }
    }
}
