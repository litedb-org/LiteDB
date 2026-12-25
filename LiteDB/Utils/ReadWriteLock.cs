using System;
using System.Threading;

namespace LiteDB.Utils
{
    /// <summary>
    /// Many readers or one writer, for locks that interrupted threads take too. ReaderWriterLockSlim cannot do that:
    /// after an interrupted wait it takes its own spin lock again to count the waiter out, and a second interrupt
    /// there loses the count. It then says "a writer waits" for ever, and no reader gets in any more. A monitor does
    /// not help either: under Native AOT an interrupt can damage its queue. So this uses single atomic steps and an
    /// event, and only the wait for the event can be interrupted.
    /// <para>
    /// New readers queue behind a waiting writer. Not recursive: a thread that enters twice can wait for itself.
    /// Enter and leave it through <see cref="UninterruptedLock"/>.
    /// </para>
    /// </summary>
    internal sealed class ReadWriteLock
    {
        private const int Writer = int.MinValue / 2, Spins = 10;
        // The number of readers, plus Writer while one is in. A reader counts itself first and looks then.
        private int _state;
        private int _waiting; // readers and writers in the queue
        private int _waitingWriters;
        // Created by the first wait. Set by whoever leaves the lock free while somebody waits.
        private ManualResetEvent _free;

        /// <param name="interrupted">Set when an interrupt came during the wait, which goes on.</param>
        internal void Enter(bool write, ref bool interrupted)
        {
            if (this.TryEnter(write)) return;
            if (Environment.ProcessorCount > 1)
            {
                for (var i = 1; i <= Spins; i++)
                {
                    Thread.SpinWait(20 * i); // the one form of spinning that an interrupt does not end
                    if (this.TryEnter(write)) return;
                }
            }
            this.Queue(write, ref interrupted);
        }

        private void Queue(bool write, ref bool interrupted)
        {
            var free = Volatile.Read(ref _free);
            if (free == null)
            {
                var created = new ManualResetEvent(false);
                free = Interlocked.CompareExchange(ref _free, created, null) ?? created;
                if (!ReferenceEquals(free, created)) created.Dispose();
            }
            // Interlocked: whoever leaves changes the state first and reads this count then. So it sees this
            // thread, or this thread sees the free lock.
            Interlocked.Increment(ref _waiting);
            if (write) Interlocked.Increment(ref _waitingWriters);
            while (true)
            {
                // The reset can take the signal from another waiter, so this thread must not sleep unless somebody
                // who has the lock will signal again.
                free.Reset();
                if (this.TryEnter(write)) break;
                if (Volatile.Read(ref _state) == 0)
                {
                    // Free, but for the writer this reader lets pass, or taken and left again just now.
                    free.Set();
                    Thread.Yield();
                    continue;
                }
                try { free.WaitOne(); }
                catch (ThreadInterruptedException) { UninterruptedLock.Note(ref interrupted); }
            }
            if (write) Interlocked.Decrement(ref _waitingWriters);
            Interlocked.Decrement(ref _waiting);
            // Readers that came together go in together.
            if (!write && Volatile.Read(ref _waiting) != 0) free.Set();
        }

        internal void Exit(bool write)
        {
            var left = write ? Interlocked.Add(ref _state, -Writer) : Interlocked.Decrement(ref _state);
            if (left == 0 && Volatile.Read(ref _waiting) != 0) Volatile.Read(ref _free).Set();
        }

        private bool TryEnter(bool write)
        {
            if (write) return Volatile.Read(ref _state) == 0 && Interlocked.CompareExchange(ref _state, Writer, 0) == 0;
            if (Volatile.Read(ref _state) < 0 || Volatile.Read(ref _waitingWriters) != 0) return false;
            if (Interlocked.Increment(ref _state) > 0) return true;
            this.Exit(false); // a writer came first; it, or a waiter, can have seen this thread for a moment
            return false;
        }
    }
}
