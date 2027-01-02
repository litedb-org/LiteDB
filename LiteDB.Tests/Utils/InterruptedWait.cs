using System;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Utils;
using Xunit;

namespace LiteDB.Tests
{
    /// <summary>
    /// Makes the calling thread meet a Thread.Interrupt exactly where it waits for one lock. A helper thread
    /// takes that lock and keeps it until the wait of the caller was interrupted and goes on, so no timing
    /// decides. Use it from tests of the collection "DirectProcessHost": the hook is static.
    /// </summary>
    internal sealed class InterruptedWait : IDisposable
    {
        internal static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);
        // A product that throws at the lock instead never reaches the hook. The lock is then free again after
        // this time, so the test ends with its own assertion.
        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);
        private readonly ManualResetEventSlim _reached = new ManualResetEventSlim();
        private readonly Thread _holder;

        private InterruptedWait(object gate)
        {
            var caller = Thread.CurrentThread;
            if (gate != null)
            {
                using var held = new ManualResetEventSlim();
                _holder = new Thread(() => Hold(gate, held)) { IsBackground = true };
                _holder.Start();
                held.Wait(Bound).Should().BeTrue();
            }
            UninterruptedLock.EntryInterrupted = () => { if (Thread.CurrentThread == caller) _reached.Set(); };
            caller.Interrupt();
        }

        /// <summary>Interrupt this thread now; it notices at its next wait, the one for <paramref name="gate"/>
        /// (a monitor or a ReadWriteLock; none: whatever the call waits for).</summary>
        internal static InterruptedWait Arm(object gate = null) => new InterruptedWait(gate);

        /// <summary>The interrupt reached a wait that goes on.</summary>
        internal bool Reached => _reached.IsSet;

        private void Hold(object gate, ManualResetEventSlim held)
        {
            var both = gate as ReadWriteLock;
            var ignored = false;
            if (both != null) both.Enter(true, ref ignored); else Monitor.Enter(gate);
            try
            {
                held.Set();
                _reached.Wait(Limit);
            }
            finally { if (both != null) both.Exit(true); else Monitor.Exit(gate); }
        }

        /// <summary>The call is over: it met the interrupt at that lock, and its thread has it back.</summary>
        internal void ReturnedToCaller()
        {
            var after = Record.Exception(() => Thread.Sleep(1));
#if !NETFRAMEWORK
            // .NET Framework holds the interrupt back while the thread runs a catch or finally block.
            this.Reached.Should().BeTrue("the call must wait for the lock that the test holds");
#endif
            after.Should().BeOfType<ThreadInterruptedException>("the caller gets its interrupt back");
        }

        public void Dispose()
        {
            UninterruptedLock.EntryInterrupted = null;
            _reached.Set();
            // The interrupt can still be pending here. An ordinary Join would throw it and skip the rest of the test.
            if (_holder != null) UninterruptedLock.Finish(() => _holder.Join(Bound)).Should().BeTrue();
        }

        internal static void OnThread(Action action) => Outcome(action).Should().BeNull();

        /// <summary>How the action ended on a thread of its own. The tests look at it last: that an interrupted
        /// call fails is no defect, what it leaves behind is.</summary>
        internal static Exception Outcome(Action action)
        {
            Exception error = null;
            var thread = new Thread(() => error = Record.Exception(action)) { IsBackground = true };
            thread.Start();
            thread.Join(Bound).Should().BeTrue("nothing may wait for ever");
            return error;
        }

        internal static object Field(object target, string name)
        {
            for (var type = target as Type ?? target.GetType(); type != null; type = type.BaseType)
            {
                var field = type.GetField(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (field != null) return field.GetValue(field.IsStatic ? null : target);
            }
            throw new MissingFieldException(name);
        }
    }
}
