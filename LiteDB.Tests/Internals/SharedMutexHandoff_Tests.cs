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
    /// waits) must notice a release by another process promptly. Where .NET implements a named mutex
    /// with flock(2) (macOS; Linux ARM64 too, as hosted runs showed) a finite WaitOne timeout polls: a
    /// 20 ms slice saw a release only when it ended, and registered a timed waiter that makes every
    /// untimed waiter poll every 100 ms. That made writer/reader handoffs next to a leasing reader cost
    /// tens of milliseconds there (perf-macos-lease). Windows and Linux x64 wake a timed waiter on release.
    /// </summary>
    public class SharedMutexHandoff_Tests
    {
        // Pairs of rounds: one cancellable wait and one untimed WaitOne() reference each, in random order.
        private const int Pairs = 20;

        // The handoff time to a cancellable waiter is compared with the untimed reference measured in the
        // same rounds: a loaded runner delays the child's wake-up for both alike (hosted Full CI legs, Linux
        // ARM64 too, showed medians near 10 ms for an exact wake-up), the slices did not. Before the fix,
        // hosted macOS measured cancellable handoffs of 0-90 ms (median about 40) on an idle runner.
        private const double AllowedExtraMs = 10.0;

        [Fact]
        public void Cancellable_wait_takes_a_mutex_another_process_released_as_promptly_as_an_untimed_wait()
        {
            var name = "litedb-handoff-" + Guid.NewGuid().ToString("N");
            using var main = SharedMutexFactory.Create(name);
            // A path, as MvccProcess's cleanup expects; the child names the mutex after its file name.
            using var child = new MvccProcess("mutex-handoff", System.IO.Path.Combine(System.IO.Path.GetTempPath(), name), null, (2 * Pairs).ToString());
            Line(child).Should().Be("ready");
            var random = new Random(3155);
            var cancellable = new double[Pairs];
            var untimed = new double[Pairs];
            for (var pair = 0; pair < Pairs; pair++)
            {
                var cancellableFirst = random.Next(2) == 0;
                for (var step = 0; step < 2; step++)
                {
                    var isCancellable = (step == 0) == cancellableFirst;
                    var latency = Handoff(main, child, isCancellable ? "wait" : "block", random);
                    if (isCancellable) cancellable[pair] = latency; else untimed[pair] = latency;
                }
            }
            Line(child).Should().Be("done");
            child.Finish().GetAwaiter().GetResult();
            static double Median(double[] values) => values.OrderBy(x => x).ElementAt(values.Length / 2);
            static string List(double[] values) => string.Join(", ", values.OrderBy(x => x).Select(x => x.ToString("0.00")));
            Median(cancellable).Should().BeLessThan(Median(untimed) + AllowedExtraMs,
                "a cancellable waiter in another process takes a released mutex about as soon as an untimed one, not at the end " +
                "of a polling slice (cancellable ms: " + List(cancellable) + "; untimed ms: " + List(untimed) + ")");
        }

        /// <summary>One round: the child waits in <paramref name="mode"/>; milliseconds from release to its acquisition.</summary>
        private static double Handoff(System.Threading.Mutex main, MvccProcess child, string mode, Random random)
        {
            // This thread owns main for the whole round; the child released it before its last line.
            main.WaitOne(TimeSpan.FromSeconds(20)).Should().BeTrue();
            child.Send(mode);
            Line(child).Should().Be("waiting");
            // The child is inside its wait; release at a random point of any slice it may poll in.
            Thread.Sleep(25 + random.Next(21));
            var released = Stopwatch.GetTimestamp();
            main.ReleaseMutex();
            var line = Line(child);
            line.Should().StartWith("acquired ");
            var acquired = long.Parse(line.Substring("acquired ".Length));
            return (acquired - released) * 1000.0 / Stopwatch.Frequency;
        }

        // The polling path, run on every platform through the per-turnstile test switch.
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
