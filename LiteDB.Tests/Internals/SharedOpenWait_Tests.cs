#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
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

        // The file of a sort is private to its engine, so the conversion shows its progress on the data file.
        [OneFileFact]
        public void A_conversion_that_sorts_changes_the_data_file()
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = file.Filename, CompactStorage = CompactStorageMode.Legacy })))
            {
                var rows = db.GetCollection("rows");
                rows.Insert(Enumerable.Range(1, 3000).Select(i => new BsonDocument { ["_id"] = i, ["key"] = (i * 7919 % 3000).ToString("D5") + new string('k', 900) }));
                rows.EnsureIndex("key");
            }
            LiteDB.Tests.Engine.IndexMigration_Tests.RewriteHeaders(file.Filename, null, header =>
            {
                header[HeaderPage.P_FILE_VERSION] = 9;
                header[EnginePragmas.P_INDEX_ORDER_VERSION] = 0;
                Array.Clear(header, EnginePragmas.P_COLLATION_STAMP, 4);
            });

            var old = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var spills = 0;
            var shown = 0;
            var previous = EngineState.ObserveSortSpill;
            EngineState.ObserveSortSpill = _ =>
            {
                spills++;
                if (File.GetLastWriteTimeUtc(file.Filename) != old) shown++;
                File.SetLastWriteTimeUtc(file.Filename, old);
            };
            try
            {
                using var db = new LiteDatabase("Filename=" + file.Filename + ";Connection=Shared");
                db.GetCollection("rows").Count().Should().Be(3000);
            }
            finally { EngineState.ObserveSortSpill = previous; }
            spills.Should().BeGreaterThan(2);
            shown.Should().Be(spills, "each written part of the sort shows that the work goes on");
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
            SetTimeout(files, int.MaxValue / 1000); // the most that the pragma takes
            new SharedOpenWait(files.Settings).Limit.Should().Be(TimeSpan.FromDays(20));
            new SharedOpenWait(new EngineSettings { Filename = files.Filename + ".missing" }).Limit.Should().Be(SharedOpenWait.DefaultLimit);
            new SharedOpenWait(new EngineSettings { Filename = files.Filename, Password = "wrong" }).Limit.Should().Be(SharedOpenWait.DefaultLimit);
        }
    }
}
#endif
