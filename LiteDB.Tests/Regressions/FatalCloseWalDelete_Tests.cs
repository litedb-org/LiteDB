using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Regressions
{
#if DEBUG || TESTING
    /// <summary>
    /// The close after a fatal I/O failure deletes an empty WAL by its path once its streams are closed.
    /// A Dispose that found that close in progress returned at once, so a new opener of the same file
    /// could commit into the WAL that the stale close then deleted: the acknowledged commit was lost.
    /// </summary>
    [Trait("Category", "IoSafety")]
    public class FatalCloseWalDelete_Tests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        [Fact]
        public void Dispose_during_a_fatal_close_waits_until_the_empty_wal_is_deleted()
        {
            using var file = new TempFile();
            var log = FileHelper.GetLogFile(file.Filename);

            try
            {
                var stale = new LiteEngine(new EngineSettings { Filename = file.Filename });
                using var atDelete = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                using var waiting = new ManualResetEventSlim();
                using var committed = new ManualResetEventSlim();
                Task failing = null, reopen = null;
                var returnedEarly = false;
                try
                {
                    stale.Insert("col", new[] { new BsonDocument { ["_id"] = 1, ["v"] = "baseline" } }, BsonAutoId.Int32);
                    stale.Checkpoint();
                    File.Exists(log).Should().BeTrue();
                    new FileInfo(log).Length.Should().Be(0, "a completed checkpoint leaves an empty WAL");

                    var paused = 0;
                    stale.SimulateBeforeEmptyLogDelete = () =>
                    {
                        if (Interlocked.Exchange(ref paused, 1) != 0) return;
                        atDelete.Set();
                        release.Wait(Timeout).Should().BeTrue();
                    };
                    stale.SimulateWaitingForClose = () => waiting.Set();

                    // A plain I/O failure stops the engine: its close runs on this thread, outside Dispose.
                    failing = Task.Run(() =>
                    {
                        Action insert = () => stale.Insert("col", FailingDocuments(), BsonAutoId.Int32);
                        insert.Should().Throw<IOException>().WithMessage("injected I/O failure");
                    });
                    atDelete.Wait(Timeout).Should().BeTrue("the fatal close reaches the empty-WAL delete");
                    File.Exists(log).Should().BeTrue();

                    // The final Dispose, then a new opener whose commit exists only in its WAL.
                    reopen = Task.Run(() =>
                    {
                        stale.Dispose();
                        using (var fresh = new LiteEngine(new EngineSettings { Filename = file.Filename }))
                        {
                            fresh.Pragma("CHECKPOINT", 0);
                            fresh.Insert("col", new[] { new BsonDocument { ["_id"] = 2, ["v"] = "acknowledged" } }, BsonAutoId.Int32)
                                .Should().Be(1);
                        }
                        new FileInfo(log).Length.Should().BeGreaterThan(0, "the acknowledged row is only in the WAL");
                        committed.Set();
                    });

                    // Fixed: Dispose waits for the paused close. Known bad: the reopen commits and closes meanwhile.
                    WaitHandle.WaitAny(new[] { waiting.WaitHandle, committed.WaitHandle }, Timeout)
                        .Should().NotBe(WaitHandle.WaitTimeout);
                    returnedEarly = committed.IsSet;
                }
                finally
                {
                    release.Set();
                    failing?.Wait(Timeout).Should().BeTrue();
                    reopen?.Wait(Timeout).Should().BeTrue();
                    stale.Dispose();
                }

                // Cold reopen: the baseline and the acknowledged WAL-only row survive.
                for (var round = 0; round < 2; round++)
                {
                    using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
                    var rows = new Dictionary<int, string>();
                    using (var reader = engine.Query("col", new Query()))
                    {
                        while (reader.Read()) rows[reader.Current["_id"].AsInt32] = reader.Current["v"].AsString;
                    }

                    rows.Should().Equal(new Dictionary<int, string> { [1] = "baseline", [2] = "acknowledged" });
                }

                returnedEarly.Should().BeFalse("Dispose must not return while a fatal close still deletes the WAL by its path");
            }
            finally
            {
                if (File.Exists(log)) File.Delete(log);
            }
        }

        private static IEnumerable<BsonDocument> FailingDocuments()
        {
            throw new IOException("injected I/O failure");
#pragma warning disable CS0162 // makes this method an iterator: it throws inside the insert's transaction
            yield break;
#pragma warning restore CS0162
        }
    }
#endif
}
