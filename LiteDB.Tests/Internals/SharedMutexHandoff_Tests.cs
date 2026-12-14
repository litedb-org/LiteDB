#if !NETFRAMEWORK
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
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
        private readonly Xunit.Abstractions.ITestOutputHelper _output;
        public SharedMutexHandoff_Tests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

        // Groups of rounds: each way of waiting once per group, in random order.
        private const int Groups = 16;
        private static readonly string[] Modes = { "wait", "poll", "timed", "slice", "block" };

        // Handoff times are compared with references measured in the same rounds, so a loaded runner
        // delays every way alike: an untimed WaitOne() (wakes on release) and a blocking 200 ms slice
        // (the control). Before the fix hosted macOS measured cancellable handoffs of 0-90 ms (median
        // about 40) on an idle runner.
        private const double AllowedExtraMs = 10.0;

        private static bool FileLockMutexes =>
            RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ||
            (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && RuntimeInformation.ProcessArchitecture == Architecture.Arm64);

        [Fact]
        public void Every_wait_takes_a_mutex_another_process_released_without_waiting_out_a_slice()
        {
            var name = "litedb-handoff-" + Guid.NewGuid().ToString("N");
            using var main = SharedMutexFactory.Create(name);
            // A path, as MvccProcess's cleanup expects; the child names the mutex after its file name.
            using var child = new MvccProcess("mutex-handoff", Path.Combine(Path.GetTempPath(), name), null, (Groups * Modes.Length).ToString());
            Line(child).Should().Be("ready");
            var random = new Random(3155);
            var latencies = Modes.ToDictionary(mode => mode, _ => new double[Groups]);
            for (var group = 0; group < Groups; group++)
                foreach (var mode in Modes.OrderBy(_ => random.Next()).ToArray())
                    latencies[mode][group] = Handoff(main, child, mode, random);
            Line(child).Should().Be("done");
            child.Finish().GetAwaiter().GetResult();
            static double Median(double[] values) => values.OrderBy(x => x).ElementAt(values.Length / 2);
            var report = string.Join("; ", Modes.Select(mode => mode + " ms: " +
                string.Join(", ", latencies[mode].OrderBy(x => x).Select(x => x.ToString("0.00")))));
            _output.WriteLine(report);
            var reference = Median(latencies["block"]);
            var control = Median(latencies["slice"]);
            if (!SharedNamedMutexWait.PollsByDefault)
            {
                // Windows, Linux x64/x86: waits block in timed slices, which is only right because a timed
                // WaitOne wakes on release here. The production waits and even a 200 ms slice must be as
                // fast as the untimed reference. (Forced polling is not asserted here: it is not used on
                // these platforms, and Windows sleeps in 15.6 ms timer ticks.)
                foreach (var mode in new[] { "wait", "timed", "slice" })
                    Median(latencies[mode]).Should().BeLessThan(reference + AllowedExtraMs,
                        $"this platform's timed waits wake on release, so a {mode} waiter is as fast as an untimed one ({report})");
            }
            else
            {
                // Where waits poll they wake within the sleep resolution: about 1 ms on Linux ARM64, about
                // 10 ms on hosted macOS VMs (Full CI medians 8-13 ms), which is too close to what 20 ms
                // slices measure there (idle medians 19-40 ms) for a timing bound to tell them apart; the
                // mechanism is pinned by Waits_never_block_in_a_timed_WaitOne_where_named_mutexes_are_file_locks.
                // Here: the blocking 200 ms slice must be visibly late on file-lock mutexes (else this test
                // could not see the delay), and every production wait must beat it.
                if (FileLockMutexes)
                    control.Should().BeGreaterThan(reference + AllowedExtraMs,
                        $"a blocking timed wait on a file-lock named mutex notices a release late ({report})");
                foreach (var mode in new[] { "wait", "poll", "timed" })
                    Median(latencies[mode]).Should().BeLessThan(Math.Max(control, reference + AllowedExtraMs),
                        $"a {mode} waiter polls and notices a release sooner than a blocking timed wait ({report})");
            }
        }

        // The mechanism itself: where a named mutex is a file lock, a finite WaitOne polls with sleeps of up
        // to 100 ms and makes untimed waiters poll too (dotnet/runtime pal mutex.cpp), so no wait may block
        // in one there; elsewhere the waits block (the counter works). Every production waiting site, each
        // against a main mutex another thread holds for 100 ms: the cancellable turnstile wait (operations,
        // pins), the timed helper (admission, bootstrap), SharedMainMutex.TryEnter (final close, open
        // validation without a slot, mapped rebuild recovery), SharedMainMutex.TryEnterQueued (attach) and
        // the turnstile's waits within a transaction's budget, with or without a begin token.
        // The turnstile and SharedMainMutex take <db>-lock after the mutex on Unix, as in production.
        // Shared linger's sites too: the idle step's one tenure reacquisition (a pin holder's wait within
        // the isolated 250 ms budget, with the disposal check), and the post-detach sweep's 2 s wait for the
        // bootstrap mutex. Its other waits are covered above (an idle drain's final close and the sweep's
        // cold close take main through SharedMainMutex.TryEnter, the cold open through the timed helper);
        // its bootstrap tries are WaitOne(0), one non-blocking try that registers no timed waiter.
        // Its exclusive handoff (S4): a requester that is not a participant waits for the bootstrap
        // mutex within its 5 s deadline; a maintenance requester only tries it (WaitOne(0)) between
        // its retries, and its DMS and admission locks are non-blocking tries.
        [Fact]
        public void Waits_never_block_in_a_timed_WaitOne_where_named_mutexes_are_file_locks()
        {
            var directory = Path.Combine(LiteDB.Client.Shared.DatabaseFileIdentity.CanonicalPath(Path.GetTempPath()), "litedb-handoff-mechanism-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var settings = new LiteDB.Engine.EngineSettings { Filename = Path.Combine(directory, "test.db") };
                var name = SharedMutexNameFactory.Create(settings.Filename, settings.SharedMutexNameStrategy);
                using var main = SharedMutexFactory.Create(name);
                using var turn = SharedMutexFactory.Create(name + ".Turn");
                using var direct = new SharedMainMutex(settings);
                // As SharedEngine builds it: on Unix every acquisition also takes <db>-lock.
                var turnstile = new SharedMutexTurnstile(turn, SharedLockFile.For(settings.Filename, customStreams: false));
                void HoldBriefly()
                {
                    using var holding = new ManualResetEventSlim();
                    var holder = new Thread(() =>
                    {
                        main.WaitOne();
                        holding.Set();
                        Thread.Sleep(100);
                        main.ReleaseMutex();
                    }) { IsBackground = true };
                    holder.Start();
                    holding.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                }
                int Count(Action wait)
                {
                    SharedNamedMutexWait.BlockingTimedWaits = 0;
                    HoldBriefly();
                    wait();
                    return SharedNamedMutexWait.BlockingTimedWaits;
                }
                var counts = new System.Collections.Generic.Dictionary<string, int>
                {
                    ["cancellable"] = Count(() => { turnstile.WaitCancellable(main, () => false); turnstile.Release(main); }),
                    ["timed"] = Count(() => { SharedNamedMutexWait.WaitOne(main, TimeSpan.FromSeconds(20)).Should().BeTrue(); main.ReleaseMutex(); }),
                    ["TryEnter"] = Count(() => { direct.TryEnter(TimeSpan.FromSeconds(20), out _).Should().BeTrue(); direct.Exit(); }),
                    ["TryEnterQueued"] = Count(() => { direct.TryEnterQueued(turn, TimeSpan.FromSeconds(20), out _).Should().BeTrue(); direct.Exit(); }),
                    // Phase 4: a transaction's wait budget, alone and with a begin cancellation token.
                    ["budget"] = Count(() => { turnstile.WaitCancellable(main, TimeSpan.FromSeconds(20), CancellationToken.None); turnstile.Release(main); }),
                    ["budget+token"] = Count(() =>
                    {
                        using var begin = new CancellationTokenSource();
                        turnstile.WaitCancellable(main, TimeSpan.FromSeconds(20), begin.Token);
                        turnstile.Release(main);
                    }),
                    // Linger: the pin holder's wait as the idle step's reacquisition makes it (SharedMutexPin.Hold:
                    // the isolated budget's remaining time, the begin token, the disposal check).
                    ["linger-reacquire"] = Count(() =>
                    {
                        using (new LiteDB.Engine.TransactionWaitBudget(TimeSpan.FromSeconds(20), isolated: true))
                            turnstile.WaitCancellable(main, LiteDB.Engine.TransactionWaitBudget.Remaining(TimeSpan.FromDays(20)),
                                CancellationToken.None, () => false);
                        turnstile.Release(main);
                    }),
                    ["linger-sweep-bootstrap"] = Count(() => { SharedLogSweep.WaitForBootstrap(main, TimeSpan.FromSeconds(20)).Should().BeTrue(); main.ReleaseMutex(); }),
                    ["linger-exclusive-request-bootstrap"] = Count(() => { SharedExclusiveRequest.WaitForBootstrap(main, TimeSpan.FromSeconds(20)).Should().BeTrue(); main.ReleaseMutex(); })
                };
                var report = string.Join(", ", counts.Select(pair => pair.Key + " " + pair.Value));
                _output.WriteLine($"polls={SharedNamedMutexWait.PollsByDefault} blocking timed WaitOne calls: {report}");
                // The platform switch: file-lock mutexes poll; Windows and Linux x64/x86 wake timed waiters on release.
                if (FileLockMutexes) SharedNamedMutexWait.PollsByDefault.Should().BeTrue("named mutexes are file locks here");
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) &&
                    (RuntimeInformation.ProcessArchitecture == Architecture.X64 || RuntimeInformation.ProcessArchitecture == Architecture.X86)))
                    SharedNamedMutexWait.PollsByDefault.Should().BeFalse("a timed WaitOne wakes on release here");
                foreach (var pair in counts)
                {
                    if (SharedNamedMutexWait.PollsByDefault)
                        pair.Value.Should().Be(0, $"{pair.Key} polls with WaitOne(0) where named mutexes are file locks ({report})");
                    else
                        pair.Value.Should().BeGreaterThan(0, $"{pair.Key} blocks in a timed WaitOne where it wakes on release ({report})");
                }
            }
            finally { WindowsFileRelease.DeleteDirectory(directory); }
        }

        // The back-off: one try per millisecond first, never more than 4 ms between tries.
        [Fact]
        public void Polling_pauses_rise_from_one_millisecond_to_at_most_four()
        {
            SharedNamedMutexWait.PauseMilliseconds(0).Should().Be(1);
            SharedNamedMutexWait.PauseMilliseconds(19).Should().Be(1);
            SharedNamedMutexWait.PauseMilliseconds(20).Should().Be(2);
            SharedNamedMutexWait.PauseMilliseconds(199).Should().Be(2);
            SharedNamedMutexWait.PauseMilliseconds(200).Should().Be(4);
            SharedNamedMutexWait.PauseMilliseconds(long.MaxValue).Should().Be(4);
        }

        // A polled timed wait for a mutex that stays held returns false at its deadline, not later.
        [Theory]
        [InlineData(50)]
        [InlineData(300)]
        public void Polled_timed_wait_for_a_held_mutex_gives_up_at_its_deadline(int milliseconds)
        {
            var name = "litedb-handoff-deadline-" + Guid.NewGuid().ToString("N");
            using var main = SharedMutexFactory.Create(name);
            using var holding = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                main.WaitOne();
                holding.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                main.ReleaseMutex();
            }) { IsBackground = true };
            holder.Start();
            holding.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
            try
            {
                var waited = Stopwatch.StartNew();
                SharedNamedMutexWait.WaitOne(main, TimeSpan.FromMilliseconds(milliseconds), polls: true).Should().BeFalse();
                waited.Elapsed.TotalMilliseconds.Should().BeGreaterOrEqualTo(milliseconds - 1, "the deadline is never shortened");
                waited.Elapsed.TotalMilliseconds.Should().BeLessThan(milliseconds * 1.5 + 100, "the wait ends after one last try past the deadline");
            }
            finally
            {
                release.Set();
                holder.Join(TimeSpan.FromSeconds(20));
            }
        }

        // A long wait for a held mutex (a long transaction elsewhere) costs little CPU: the polls back
        // off to one try every 4 ms; elsewhere the wait blocks. cpu-poll forces the polling on every
        // platform. Measured as the child's process CPU time (runtime background threads included).
        [Theory]
        [InlineData("cpu-wait")]
        [InlineData("cpu-poll")]
        [InlineData("cpu-timed")]
        public void A_long_wait_for_a_held_mutex_costs_little_cpu(string mode)
        {
            var name = "litedb-handoff-cpu-" + Guid.NewGuid().ToString("N");
            using var main = SharedMutexFactory.Create(name);
            using var child = new MvccProcess("mutex-handoff", Path.Combine(Path.GetTempPath(), name), null, "1");
            Line(child).Should().Be("ready");
            main.WaitOne(TimeSpan.FromSeconds(20)).Should().BeTrue();
            child.Send(mode);
            Line(child).Should().Be("waiting");
            Thread.Sleep(3000);
            main.ReleaseMutex();
            var parts = Line(child).Split(' ');
            parts[0].Should().Be("acquired");
            var cpu = double.Parse(parts[3], CultureInfo.InvariantCulture);
            var wall = double.Parse(parts[5], CultureInfo.InvariantCulture);
            Line(child).Should().Be("done");
            child.Finish().GetAwaiter().GetResult();
            var perSecond = cpu / (wall / 1000.0);
            _output.WriteLine($"{mode}: polls={SharedNamedMutexWait.PollsByDefault} cpu {cpu:0.0} ms over {wall:0} ms waiting = {perSecond:0.0} ms CPU per waiting second");
            wall.Should().BeGreaterThan(2500, "the child waited while this process held the mutex");
            perSecond.Should().BeLessThan(100, "a waiting process must not spin (a busy loop costs 1000 ms per second)");
        }

        /// <summary>One round: the child waits in <paramref name="mode"/>; milliseconds from release to its acquisition.</summary>
        private static double Handoff(Mutex main, MvccProcess child, string mode, Random random)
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
