#if !NETFRAMEWORK
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// A cancellable wait for the shared mutex (every blocking acquisition since Dispose can end
    /// waits) must notice a release by another process promptly. On macOS .NET implements a named
    /// mutex with flock(2), and a finite WaitOne timeout there polls: a 20 ms slice saw a release only
    /// when it ended, and registered a timed waiter that makes every untimed waiter poll every 100 ms.
    /// That made writer/reader handoffs next to a leasing reader cost tens of milliseconds on macOS
    /// only (perf-macos-lease). Linux and Windows wake a timed waiter on release.
    /// </summary>
    public class SharedMutexHandoff_Tests
    {
        private const int Rounds = 30;

        [Fact]
        public void Cancellable_wait_takes_a_mutex_another_process_released_within_milliseconds()
        {
            var name = "litedb-handoff-" + Guid.NewGuid().ToString("N");
            using var main = SharedMutexFactory.Create(name);
            // A path, as MvccProcess's cleanup expects; the child names the mutex after its file name.
            using var child = new MvccProcess("mutex-handoff", System.IO.Path.Combine(System.IO.Path.GetTempPath(), name), null, Rounds.ToString());
            Line(child).Should().Be("ready");
            var random = new Random(3155);
            var latencies = new double[Rounds];
            for (var round = 0; round < Rounds; round++)
            {
                // This thread owns main for the whole round; the child released it before its last line.
                main.WaitOne(TimeSpan.FromSeconds(20)).Should().BeTrue();
                child.Send("wait");
                Line(child).Should().Be("waiting");
                // The child is inside its wait; release at a random point of any slice it may poll in.
                Thread.Sleep(25 + random.Next(21));
                var released = Stopwatch.GetTimestamp();
                main.ReleaseMutex();
                var line = Line(child);
                line.Should().StartWith("acquired ");
                var acquired = long.Parse(line.Substring("acquired ".Length));
                latencies[round] = (acquired - released) * 1000.0 / Stopwatch.Frequency;
            }
            Line(child).Should().Be("done");
            child.Finish().GetAwaiter().GetResult();
            var sorted = latencies.OrderBy(x => x).ToArray();
            var median = sorted[Rounds / 2];
            median.Should().BeLessThan(5.0,
                "a waiter in another process takes a released mutex within milliseconds, not at the end of a polling slice " +
                "(latencies ms: " + string.Join(", ", sorted.Select(x => x.ToString("0.00"))) + ")");
        }

        // The macOS polling path, run on every platform through the per-turnstile test switch.
        [Fact]
        public void Polling_wait_takes_a_free_mutex_even_when_cancelled_and_gives_the_turnstile_back()
        {
            var name = "litedb-handoff-grant-" + Guid.NewGuid().ToString("N");
            using var main = SharedMutexFactory.Create(name);
            using var turn = SharedMutexFactory.Create(name + ".Turn");
            var turnstile = new SharedMutexTurnstile(turn) { Polls = true };
            turnstile.WaitCancellable(main, () => true);
            main.ReleaseMutex();
            turnstile.HasWaiter().Should().BeFalse("the turnstile was given back");
        }

        [Theory]
        [InlineData("main")]
        [InlineData("turn")]
        public void Polling_wait_for_a_held_gate_ends_when_cancelled_and_leaves_both_gates_free(string gate)
        {
            var name = "litedb-handoff-cancel-" + Guid.NewGuid().ToString("N");
            using var main = SharedMutexFactory.Create(name);
            using var turn = SharedMutexFactory.Create(name + ".Turn");
            var turnstile = new SharedMutexTurnstile(turn) { Polls = true };
            var held = gate == "main" ? main : turn;
            using var holding = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                held.WaitOne();
                holding.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                held.ReleaseMutex();
            }) { IsBackground = true };
            holder.Start();
            holding.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
            var cancelled = 0;
            var wait = Task.Run(() => turnstile.WaitCancellable(main, () => Volatile.Read(ref cancelled) != 0));
            wait.Wait(200).Should().BeFalse("the gate is held");
            Volatile.Write(ref cancelled, 1);
            var ended = Stopwatch.StartNew();
            Action awaitEnd = () => wait.Wait(TimeSpan.FromSeconds(20));
            awaitEnd.Should().Throw<AggregateException>().WithInnerException<ObjectDisposedException>();
            ended.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
            release.Set();
            holder.Join(TimeSpan.FromSeconds(20)).Should().BeTrue();
            turnstile.HasWaiter().Should().BeFalse("the cancelled wait gave the turnstile back");
            var free = Task.Run(() =>
            {
                var got = main.WaitOne(TimeSpan.FromSeconds(5));
                if (got) main.ReleaseMutex();
                return got;
            });
            free.Result.Should().BeTrue("the cancelled wait did not keep main");
        }

        private static string Line(MvccProcess child) => child.ReadLine(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
    }
}
#endif
