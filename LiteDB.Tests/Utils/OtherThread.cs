using System;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace LiteDB.Tests.Utils
{
    /// <summary>
    /// Runs an action on a thread of its own, outside the transaction of the calling thread, and waits for it. Waiting for
    /// a task can run it on the calling thread instead.
    /// </summary>
    internal static class OtherThread
    {
        internal static void Run(Action action)
        {
            ExceptionDispatchInfo failure = null;
            var thread = new Thread(() =>
            {
                try { action(); }
                catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            });
            thread.Start();
            thread.Join();
            failure?.Throw();
        }
    }
}
