using System;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    // Infrastructure outlives its opening call and must never capture request state.
    internal static class SharedBackground
    {
        internal static Timer CreateTimer(TimerCallback callback, object state, TimeSpan due, TimeSpan period)
        {
            if (ExecutionContext.IsFlowSuppressed()) return new Timer(callback, state, due, period);
            using (ExecutionContext.SuppressFlow()) return new Timer(callback, state, due, period);
        }

        /// <summary>
        /// Stop a timer on a thread of the application. That takes a lock of the runtime, where an interrupt
        /// ends the call: the timer runs on, and what the caller does next never happens.
        /// </summary>
        internal static void End(Timer timer)
        {
            if (timer != null) UninterruptedLock.Finish(timer.Dispose);
        }

        internal static void Start(Thread thread)
        {
            if (ExecutionContext.IsFlowSuppressed()) thread.Start();
            else using (ExecutionContext.SuppressFlow()) thread.Start();
        }
    }
}
