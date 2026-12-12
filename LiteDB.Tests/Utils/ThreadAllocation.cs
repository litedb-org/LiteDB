#if NET8_0_OR_GREATER
using System;

namespace LiteDB.Tests
{
    /// <summary>
    /// Exact managed allocations of the calling thread over an action.
    /// </summary>
    /// <remarks>
    /// <see cref="GC.GetAllocatedBytesForCurrentThread"/> reports the thread's allocated bytes minus
    /// the unused tail of its allocation context. At the end of a background GC's mark phase the
    /// runtime voids every thread's allocation context without crediting that tail back (gc.cpp
    /// <c>repair_allocation_contexts(FALSE)</c>), so the counter jumps by up to one allocation
    /// quantum while the thread allocates nothing; another test's allocations can start that GC at
    /// any time. A blocking GC retires every context with exact accounting and leaves it empty, and
    /// voiding an empty context changes nothing. Starting the window right after one therefore makes
    /// the counter move only when this thread allocates.
    /// </remarks>
    internal static class ThreadAllocation
    {
        internal static long Measure(Action action)
        {
            GC.Collect(0, GCCollectionMode.Forced, blocking: true);
            var before = GC.GetAllocatedBytesForCurrentThread();
            action();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }
}
#endif
