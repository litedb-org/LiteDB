using System;
using System.Diagnostics;
using System.Threading;
using LiteDB.Client.Shared;

namespace LiteDB.Tests
{
    internal static class SharedDmsWait
    {
        /// <summary>Take shared DMS as an opener does, retrying until <paramref name="timeout"/>.</summary>
        internal static void ShareDms(this SharedRangeLocks locks, TimeSpan? timeout = null)
        {
            var elapsed = Stopwatch.StartNew();
            while (!locks.TryShareDms())
            {
                if (elapsed.Elapsed >= (timeout ?? TimeSpan.FromSeconds(60))) throw new TimeoutException("Shared DMS stayed held.");
                Thread.Sleep(1);
            }
        }
    }
}
