#if NET8_0_OR_GREATER
using System;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;
using Xunit.Abstractions;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    // An attach has one validation limit, counted from its claim: the wait for its request's
    // turn, the turnstile and main share it. Each test holds main with an open transaction, so
    // the attach cannot succeed, and reads how long a real child process took to give up. The limit
    // is the TIMEOUT pragma, which the child reads from the file.
    [Collection("SharedOneFilePublication")]
    public class SharedWriterTenureAttachLimit_Tests
    {
        private static readonly TimeSpan Generous = TimeSpan.FromSeconds(20);
        private const int Limit = 5000;
        // Scheduling slack on top of the limit; the waits it must tell apart differ by 2 s or more.
        private const int Slack = 1300;
        private readonly ITestOutputHelper _output;
        public SharedWriterTenureAttachLimit_Tests(ITestOutputHelper output) => _output = output;

        [OneFileFact]
        public void Attach_waiting_for_its_request_turn_fails_at_its_limit_and_leaves_no_request()
        {
            using var files = new SharedOneFilePublicationFixture();
            SetLimit(files);
            using (var holder = new SharedEngine(files.Settings))
            {
                holder.Update("docs", new[] { Row(1, 1) }).Should().Be(1);
                var authority = holder.MappedReaderTable.Authority;
                // Synchronous waits only: the explicit transaction belongs to this thread.
                holder.BeginTrans().Should().BeTrue();
                holder.Update("docs", new[] { Row(1, 2) }).Should().Be(1);
                using var older = new OlderRequest(authority);
                using var child = new MvccProcess("one-file-attach-plain", files.Filename, null);
                child.Expect("starting").GetAwaiter().GetResult();
                // The older request stays live: the attach never gets its turn.
                var line = child.ReadLine(Generous).GetAwaiter().GetResult();
                _output.WriteLine(line);
                var elapsed = Failed(line);
                elapsed.Should().BeInRange(Limit - 500, Limit + Slack, "the request's turn is part of the attach's one limit");
                var block = BlockOf(authority, child.ProcessId);
                authority.Map.Load(block + SharedMemoryLayout.TenureRequest).Should().Be(0, "the refused attach retired its request");
                authority.Map.Load(block + SharedMemoryLayout.RequestExpiry).Should().Be(0);
                older.Dispose();
                authority.Requests.HasPressure(Environment.TickCount64).Should().BeFalse("no request is left behind");
                holder.Commit().Should().BeTrue();
                child.Send("close"); child.Expect("done").GetAwaiter().GetResult(); child.Finish().GetAwaiter().GetResult();
            }
            using var cold = new LiteDatabase(files.Filename);
            Verify(cold, 2);
        }

        [OneFileFact]
        public void Attach_gives_the_turnstile_and_main_only_what_its_request_wait_left()
        {
            using var files = new SharedOneFilePublicationFixture();
            SetLimit(files);
            using (var holder = new SharedEngine(files.Settings))
            {
                holder.Update("docs", new[] { Row(1, 1) }).Should().Be(1);
                var authority = holder.MappedReaderTable.Authority;
                holder.BeginTrans().Should().BeTrue();
                holder.Update("docs", new[] { Row(1, 2) }).Should().Be(1);
                var name = SharedMutexNameFactory.Create(files.Filename, files.Settings.SharedMutexNameStrategy);
                var older = new OlderRequest(authority);
                using var queued = new ManualResetEventSlim();
                Exception failure = null;
                using var child = new MvccProcess("one-file-attach-plain", files.Filename, null);
                child.Expect("starting").GetAwaiter().GetResult();
                // 2 s waiting for the request's turn, then 2.5 s behind another waiter at the
                // turnstile, then main (held by the transaction) for whatever is left: the attach
                // must give up at its limit. Separate limits per wait would take 7 s or more.
                var waiter = new Thread(() => failure = Record.Exception(() =>
                {
                    using var turn = SharedMutexFactory.Create(name + ".Turn");
                    Thread.Sleep(2000);
                    turn.WaitOne(Generous).Should().BeTrue();
                    try { queued.Set(); Thread.Sleep(2500); }
                    finally { turn.ReleaseMutex(); }
                })) { IsBackground = true };
                waiter.Start();
                try
                {
                    queued.Wait(Generous).Should().BeTrue();
                    older.Dispose(); // the attach's turn, but the turnstile is taken
                    var line = child.ReadLine(Generous).GetAwaiter().GetResult();
                    _output.WriteLine(line);
                    Failed(line).Should().BeInRange(Limit - 500, Limit + Slack, "the turnstile and main got only what was left");
                }
                finally { older.Dispose(); waiter.Join(Generous); }
                failure.Should().BeNull();
                authority.Map.Load(BlockOf(authority, child.ProcessId) + SharedMemoryLayout.TenureRequest).Should().Be(0);
                holder.Commit().Should().BeTrue();
                child.Send("close"); child.Expect("done").GetAwaiter().GetResult(); child.Finish().GetAwaiter().GetResult();
            }
            using var cold = new LiteDatabase(files.Filename);
            Verify(cold, 2);
        }

        [OneFileFact]
        public void Attach_takes_an_abandoned_turnstile_as_its_own()
        {
            using var files = new SharedOneFilePublicationFixture();
            using (var holder = new SharedEngine(files.Settings))
            {
                holder.Update("docs", new[] { Row(1, 1) }).Should().Be(1);
                // A waiter that died queued at the turnstile: a real process killed while owning it.
                using (var dead = new MvccProcess("hold-turnstile", files.Filename, null))
                {
                    dead.Expect("held").GetAwaiter().GetResult();
                    dead.Kill(sharedFilesRemainOpen: true).GetAwaiter().GetResult();
                }
                using var child = new MvccProcess("one-file-attach-plain", files.Filename, null);
                child.Expect("starting").GetAwaiter().GetResult();
                var line = child.ReadLine(Generous).GetAwaiter().GetResult();
                _output.WriteLine(line);
                line.Should().StartWith("attached", "an abandoned turnstile guards nothing and belongs to the next waiter");
                holder.Update("docs", new[] { Row(1, 2) }).Should().Be(1);
                child.Send("close"); child.Expect("done").GetAwaiter().GetResult(); child.Finish().GetAwaiter().GetResult();
            }
            using var cold = new LiteDatabase(files.Filename);
            Verify(cold, 2);
        }

        private static void SetLimit(SharedOneFilePublicationFixture files)
        {
            using var db = new LiteDatabase(files.Filename);
            db.Timeout = TimeSpan.FromMilliseconds(Limit);
        }

        private static int Failed(string line)
        {
            line.Should().StartWith("failed ").And.Contain("LiteException: ").And.Contain("within 00:00:05")
                .And.EndWith(SharedMemoryAuthority.WriterBusy);
            return int.Parse(line.Split(' ')[1]);
        }

        private static long Block(SharedMemoryAuthority authority, int slot) =>
            SharedMemoryLayout.Blocks + (long)slot * authority.Header.Stride;

        // The child's block, Ready or already released.
        private static long BlockOf(SharedMemoryAuthority authority, int processId) =>
            Block(authority, Enumerable.Range(0, authority.Header.Processes)
                .Single(slot => slot != authority.Slot && authority.Map.Load(Block(authority, slot) + 48) == processId));

        // Another process's live request, older than any the child takes, renewed as its timer would.
        // The last slot: the attaching child claims the lowest free one.
        private sealed class OlderRequest : IDisposable
        {
            private readonly SharedMemoryAuthority _authority;
            private readonly long _block;
            private readonly Thread _renewal;
            private readonly ManualResetEventSlim _stop = new ManualResetEventSlim();
            private int _disposed;

            internal OlderRequest(SharedMemoryAuthority authority)
            {
                _authority = authority;
                var map = authority.Map;
                _block = Block(authority, authority.Header.Processes - 1);
                map.Load(_block).Should().Be(0);
                map.Write(_block + 16, Guid.NewGuid().ToByteArray());
                map.Store(_block, 1);
                map.Store(_block + SharedMemoryLayout.RequestExpiry, Environment.TickCount64 + SharedWriterRequests.ExpiryMilliseconds);
                map.Store(_block + SharedMemoryLayout.TenureRequest, map.Increment(SharedMemoryLayout.RequestSequence));
                _renewal = new Thread(() =>
                {
                    do map.Store(_block + SharedMemoryLayout.RequestExpiry, Environment.TickCount64 + SharedWriterRequests.ExpiryMilliseconds);
                    while (!_stop.Wait(20));
                }) { IsBackground = true };
                _renewal.Start();
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                _stop.Set();
                _renewal.Join();
                _authority.Map.Zero(_block, _authority.Header.Stride);
                _stop.Dispose();
            }
        }
    }
}
#endif
