#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    // Review finding 2 of #3146: an open waits for a busy process as an operation does, by TIMEOUT.
    // It gave up after five seconds, so all but one process failed at the first start after an upgrade.
    [Collection("SharedOneFilePublication")]
    public class SharedOpenWait_Tests
    {
        private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);
        // Longer than the limit that every open had before.
        private static readonly TimeSpan Busy = TimeSpan.FromSeconds(6);

        private static void SetTimeout(SharedOneFilePublicationFixture files, int seconds)
        {
            using var db = new LiteDatabase(new ConnectionString { Filename = files.Filename, Password = files.Settings.Password });
            db.Timeout = TimeSpan.FromSeconds(seconds);
        }

        [OneFileFact]
        public async Task Open_waits_for_a_transaction_that_is_longer_than_five_seconds()
        {
            using var files = new SharedOneFilePublicationFixture();
            using (var holder = new SharedEngine(files.Settings))
            {
                using var child = new MvccProcess("one-file-attach-plain", files.Filename, null);
                var holding = new Thread(() =>
                {
                    holder.BeginTrans();
                    holder.Update("docs", new[] { Row(1, 1) });
                    child.Expect("starting").GetAwaiter().GetResult();
                    Thread.Sleep(Busy);
                    holder.Commit();
                });
                holding.Start();
                holding.Join();
                var line = await child.ReadLine(Generous);
                line.Should().StartWith("attached ");
                int.Parse(line.Split(' ')[1]).Should().BeGreaterThan(5000, "the open had to wait for the transaction");
                child.Send("close");
                await child.Expect("done");
                await child.Finish();
            }
            using var cold = new LiteDatabase(files.Filename);
            Verify(cold, 1);
        }

        // A thread that stands for a process which opens, converts, closes or rebuilds the database.
        private sealed class Bootstrap : IDisposable
        {
            private readonly ManualResetEventSlim _held = new ManualResetEventSlim(), _release = new ManualResetEventSlim();
            private readonly Thread _thread;
            internal Bootstrap(string filename)
            {
                _thread = new Thread(() =>
                {
                    using var mutex = SharedMutexFactory.Create(SharedMutexNameFactory.CreateUsingSha1(SharedMemoryAuthority.PathFor(filename)) + ".Bootstrap");
                    mutex.WaitOne();
                    _held.Set();
                    _release.Wait();
                    mutex.ReleaseMutex();
                }) { IsBackground = true };
                _thread.Start();
                _held.Wait(Generous).Should().BeTrue();
            }
            internal void Release() => _release.Set();
            public void Dispose() { _release.Set(); _thread.Join(); }
        }

        [OneFileFact]
        public void Open_waits_for_a_bootstrap_that_is_longer_than_five_seconds()
        {
            using var files = new SharedOneFilePublicationFixture();
            using var bootstrap = new Bootstrap(files.Filename);
            using var timer = new Timer(_ => bootstrap.Release(), null, Busy, Timeout.InfiniteTimeSpan);
            using var engine = new SharedEngine(files.Settings);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            Verify(db, 0);
        }

        [OneFileFact]
        public void Open_behind_a_bootstrap_that_does_nothing_ends_in_a_lock_timeout_that_names_the_cause()
        {
            using var files = new SharedOneFilePublicationFixture();
            SetTimeout(files, 1);
            using (new Bootstrap(files.Filename))
            {
                Action open = () => { using var engine = new SharedEngine(files.Settings); };
                open.Should().Throw<LiteException>().WithMessage("*test.db*00:00:01*TIMEOUT*another process is opening, closing or rebuilding it*")
                    .Which.ErrorCode.Should().Be(LiteException.LOCK_TIMEOUT);
            }
            using var opened = new SharedEngine(files.Settings);
        }

        // A conversion of a large file takes longer than any limit. As long as it changes files, others wait.
        [OneFileTheory]
        [InlineData("")]
        [InlineData("-log")]
        [InlineData("-tmp")]
        [InlineData("-temp")]
        public void Open_waits_past_its_limit_while_the_other_process_works_on_the_files(string suffix)
        {
            using var files = new SharedOneFilePublicationFixture();
            SetTimeout(files, 1);
            var worked = FileHelper.GetSuffixFile(files.Filename, suffix, false);
            using var bootstrap = new Bootstrap(files.Filename);
            var looks = 0;
            SharedOpenWait.Looking = () =>
            {
                looks++;
                // Every look, also the last, finds a change of this one file.
                if (suffix == "") File.SetLastWriteTimeUtc(worked, new DateTime(2026, 1, looks, 0, 0, 0, DateTimeKind.Utc));
                else if (looks < 5) File.AppendAllText(worked, "work");
                else File.Delete(worked);
                if (looks == 5) bootstrap.Release();
            };
            try
            {
                using var engine = new SharedEngine(files.Settings);
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                Verify(db, 0);
            }
            finally { SharedOpenWait.Looking = null; }
            looks.Should().BeGreaterOrEqualTo(5, "the limit of one second passed several times");
        }

        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public void Limit_is_the_pragma_of_the_file_or_the_default(string password)
        {
            using var files = new SharedOneFilePublicationFixture(password);
            new SharedOpenWait(files.Settings).Limit.Should().Be(TimeSpan.FromSeconds(60));
            SetTimeout(files, 7);
            new SharedOpenWait(files.Settings).Limit.Should().Be(TimeSpan.FromSeconds(7));
            SetTimeout(files, int.MaxValue);
            new SharedOpenWait(files.Settings).Limit.Should().Be(TimeSpan.FromDays(20));
            new SharedOpenWait(new EngineSettings { Filename = files.Filename + ".missing" }).Limit.Should().Be(SharedOpenWait.DefaultLimit);
            new SharedOpenWait(new EngineSettings { Filename = files.Filename, Password = "wrong" }).Limit.Should().Be(SharedOpenWait.DefaultLimit);
        }
    }
}
#endif
