using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Utils;
using Xunit;
using static LiteDB.Tests.InterruptedWait;

namespace LiteDB.Tests.Utils
{
    public class ReadWriteLock_Tests
    {
        /// <summary>
        /// With ReaderWriterLockSlim, a second interrupt right after an interrupted wait left "a writer waits" behind,
        /// and every later reader waited for ever: InterruptStress_Tests.Direct hung that way in a hosted run.
        /// </summary>
        [Fact]
        public void Threads_that_are_interrupted_all_the_time_leave_nothing_behind()
        {
            var gate = new ReadWriteLock();
            var stop = false;
            int readers = 0, writers = 0, broken = 0, entered = 0;
            var threads = Enumerable.Range(0, 8).Select(i => new Thread(() =>
            {
                while (!Volatile.Read(ref stop))
                {
                    try
                    {
                        if (i % 2 == 0)
                        {
                            using (UninterruptedLock.EnterWrite(gate))
                            {
                                if (Interlocked.Increment(ref writers) != 1 || Volatile.Read(ref readers) != 0) Interlocked.Increment(ref broken);
                                Thread.SpinWait(200);
                                Interlocked.Decrement(ref writers);
                            }
                        }
                        else
                        {
                            using (UninterruptedLock.EnterRead(gate))
                            {
                                Interlocked.Increment(ref readers);
                                if (Volatile.Read(ref writers) != 0) Interlocked.Increment(ref broken);
                                Thread.SpinWait(50);
                                Interlocked.Decrement(ref readers);
                            }
                        }
                        Interlocked.Increment(ref entered);
                        Thread.Sleep(0); // where the thread gets its interrupt back
                    }
                    catch (ThreadInterruptedException) { }
                }
            }) { IsBackground = true }).ToArray();
            foreach (var thread in threads) thread.Start();
            var clock = Stopwatch.StartNew();
            var random = new Random(1);
            try
            {
                while (clock.ElapsedMilliseconds < 1000) threads[random.Next(threads.Length)].Interrupt();
            }
            finally { Volatile.Write(ref stop, true); }

            foreach (var thread in threads) thread.Join(Bound).Should().BeTrue("nothing may wait for ever");
            broken.Should().Be(0, "a writer is alone");
            entered.Should().BeGreaterThan(0);
            OnThread(() => { using (UninterruptedLock.EnterWrite(gate)) { } });
            OnThread(() => { using (UninterruptedLock.EnterRead(gate)) { } });
        }

        [Fact]
        public void Readers_share_and_a_waiting_writer_goes_before_new_readers()
        {
            var gate = new ReadWriteLock();
            var order = "";
            Thread writer, late;
            using (UninterruptedLock.EnterRead(gate))
            {
                OnThread(() => { using (UninterruptedLock.EnterRead(gate)) order += "r"; });
                writer = Start(() => { using (UninterruptedLock.EnterWrite(gate)) order += "w"; });
                late = Start(() => { using (UninterruptedLock.EnterRead(gate)) order += "l"; });
                order.Should().Be("r", "the writer waits for the reader, and the late reader for the writer");
            }
            writer.Join(Bound).Should().BeTrue();
            late.Join(Bound).Should().BeTrue();
            order.Should().Be("rwl");
        }

        // Returns once the thread waits.
        private static Thread Start(Action action)
        {
            var thread = new Thread(() => action()) { IsBackground = true };
            thread.Start();
            SpinWait.SpinUntil(() => (thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, Bound).Should().BeTrue();
            return thread;
        }
    }
}
