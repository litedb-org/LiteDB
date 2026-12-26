using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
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
                        Action insert = () => stale.Insert("col", FailingDocuments(stale), BsonAutoId.Int32);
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

        /// <summary>
        /// A caller-supplied log stream's write runs under the lock LiteDB takes on that stream, and the
        /// fatal teardown's empty-WAL check takes the same lock. A Dispose called from inside that write
        /// must not wait for the teardown (deadlock); a caller log is never deleted by path anyway.
        /// </summary>
        [Fact]
        public void Dispose_from_inside_a_caller_log_write_does_not_wait_for_a_teardown_needing_that_stream()
        {
            var log = new CallbackStream();
            var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = log });
            engine.Insert("a", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            engine.Insert("b", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);

            using var inWrite = new ManualResetEventSlim();
            using var disposeReturned = new ManualResetEventSlim();
            Exception sawDisposed = null;
            var armed = 1;
            log.OnWrite = () =>
            {
                if (Interlocked.Exchange(ref armed, 0) == 0) return;
                inWrite.Set();
                // Wait until the other thread's fatal teardown claimed the close, then dispose from here.
                var started = SpinWait.SpinUntil(() => IsDisposed(engine), Timeout);
                if (!started) sawDisposed = new TimeoutException("the fatal teardown never started");
                engine.Dispose();
                disposeReturned.Set();
            };

            var writer = new Thread(() =>
            {
                try { engine.Insert("a", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32); }
                catch (Exception) { /* the engine was closed under this commit */ }
            }) { IsBackground = true };
            var failing = new Thread(() =>
            {
                inWrite.Wait(Timeout);
                try { engine.Insert("b", FailingDocuments(engine), BsonAutoId.Int32); }
                catch (IOException) { /* expected: the injected failure stops the engine */ }
            }) { IsBackground = true };
            writer.Start();
            failing.Start();

            inWrite.Wait(Timeout).Should().BeTrue("the commit reaches the caller log write");
            disposeReturned.Wait(TimeSpan.FromSeconds(10)).Should()
                .BeTrue("Dispose inside the caller log write must not wait for a teardown that needs that stream's lock");
            sawDisposed.Should().BeNull();
            writer.Join(Timeout).Should().BeTrue();
            failing.Join(Timeout).Should().BeTrue();
            engine.Dispose();
        }

        /// <summary>
        /// A caller temp stream gets no exemption: the teardown never takes its lock, and its file WAL is
        /// still deleted by path. A Dispose from inside a sort spill to that stream waits for the teardown.
        /// </summary>
        [Fact]
        public void Dispose_from_inside_a_caller_temp_write_waits_for_a_teardown_deleting_a_file_wal()
        {
            using var file = new TempFile();
            var log = FileHelper.GetLogFile(file.Filename);
            var temp = new CallbackStream();
            var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, TempStream = temp });
            try
            {
                using var database = new LiteDatabase(engine, disposeOnClose: false);
                database.GetCollection("docs").InsertBulk(Enumerable.Range(0, 12000).Select(i => new BsonDocument
                {
                    ["_id"] = i,
                    ["sort"] = i.ToString("D6") + new string('x', 100)
                }));
                engine.Insert("b", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
                engine.Checkpoint();
                new FileInfo(log).Length.Should().Be(0);

                using var inTemp = new ManualResetEventSlim();
                using var atDelete = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                using var waiting = new ManualResetEventSlim();
                using var disposeReturned = new ManualResetEventSlim();
                engine.SimulateBeforeEmptyLogDelete = PauseOnce(atDelete, release);
                engine.SimulateWaitingForClose = () => waiting.Set();
                var armed = 1;
                temp.OnWrite = () =>
                {
                    if (Interlocked.Exchange(ref armed, 0) == 0) return;
                    inTemp.Set();
                    SpinWait.SpinUntil(() => IsDisposed(engine), Timeout).Should().BeTrue();
                    engine.Dispose();
                    disposeReturned.Set();
                };

                var sorting = Background(() =>
                {
                    using var reader = database.Execute("SELECT * FROM docs ORDER BY sort");
                    while (reader.Read()) { }
                });
                var failing = Background(() =>
                {
                    inTemp.Wait(Timeout);
                    engine.Insert("b", FailingDocuments(engine), BsonAutoId.Int32);
                });

                inTemp.Wait(Timeout).Should().BeTrue("the sort spills to the caller temp stream");
                atDelete.Wait(Timeout).Should().BeTrue("the teardown does not need the temp stream's lock");
                WaitHandle.WaitAny(new[] { waiting.WaitHandle, disposeReturned.WaitHandle }, Timeout)
                    .Should().NotBe(WaitHandle.WaitTimeout);
                var returnedEarly = disposeReturned.IsSet;
                release.Set();

                disposeReturned.Wait(Timeout).Should().BeTrue("the teardown finishes without the temp stream's lock");
                sorting.Join(Timeout).Should().BeTrue();
                failing.Join(Timeout).Should().BeTrue();
                returnedEarly.Should().BeFalse("a temp stream callback must not skip waiting for a teardown that deletes a file WAL");
                File.Exists(log).Should().BeFalse("the teardown deleted its empty WAL");
            }
            finally
            {
                engine.Dispose();
                if (File.Exists(log)) File.Delete(log);
            }
        }

        /// <summary>
        /// A Dispose from inside a caller data stream's read returns at once (the teardown may need that
        /// stream's lock), but the teardown then keeps its file WAL: a reopen's WAL-only commit survives.
        /// </summary>
        [Fact]
        public void Dispose_from_inside_a_caller_data_read_keeps_the_file_wal_for_a_reopen()
        {
            using var file = new TempFile();
            var log = FileHelper.GetLogFile(file.Filename);
            var data = new CallbackStream();
            EngineSettings Settings() => new EngineSettings { Filename = file.Filename, DataStream = data };
            try
            {
                using (var seed = new LiteEngine(Settings()))
                {
                    seed.Insert("a", Enumerable.Range(1, 3000).Select(i => new BsonDocument { ["_id"] = i, ["v"] = new string('a', 200) }), BsonAutoId.Int32);
                    seed.Insert("b", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
                    seed.Checkpoint();
                }

                // A fresh engine: the pages of "a" are not cached, so reading them calls the data stream.
                var stale = new LiteEngine(Settings());
                using var inRead = new ManualResetEventSlim();
                using var atDelete = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                Thread reading = null, failing = null;
                var disposeReturned = false;
                try
                {
                    stale.Insert("b", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32);
                    stale.Checkpoint();
                    new FileInfo(log).Length.Should().Be(0);

                    stale.SimulateBeforeEmptyLogDelete = PauseOnce(atDelete, release);

                    // Park the query before its first data read (outside the stream's lock) until the
                    // teardown is paused, then let the read call Dispose under that lock.
                    using var atRead = new ManualResetEventSlim();
                    using var go = new ManualResetEventSlim();
                    var readerThread = 0;
                    var parked = 0;
                    stale.BeforePageRead = (position, origin) =>
                    {
                        if (origin != FileOrigin.Data || Environment.CurrentManagedThreadId != Volatile.Read(ref readerThread)) return;
                        if (Interlocked.Exchange(ref parked, 1) != 0) return;
                        atRead.Set();
                        go.Wait(Timeout).Should().BeTrue();
                    };
                    var armed = 0;
                    data.OnRead = () =>
                    {
                        if (Environment.CurrentManagedThreadId != Volatile.Read(ref readerThread)) return;
                        if (Interlocked.Exchange(ref armed, 0) == 0) return;
                        inRead.Set();
                        Monitor.IsEntered(data).Should().BeTrue("LiteDB holds the caller stream's lock around its read");
                        IsDisposed(stale).Should().BeTrue();
                        stale.Dispose();
                        disposeReturned = true;
                        // End the read here: the closed engine's cache cannot take back a page read now.
                        throw new IOException("read stopped after Dispose");
                    };

                    reading = Background(() =>
                    {
                        Volatile.Write(ref readerThread, Environment.CurrentManagedThreadId);
                        using var reader = stale.Query("a", new Query());
                        while (reader.Read()) { }
                    });
                    atRead.Wait(Timeout).Should().BeTrue("the query reaches an uncached page of the caller data stream");

                    failing = Background(() => stale.Insert("b", FailingDocuments(stale), BsonAutoId.Int32));
                    atDelete.Wait(Timeout).Should().BeTrue("the fatal close reaches the empty-WAL delete");

                    Volatile.Write(ref armed, 1);
                    go.Set();
                    inRead.Wait(Timeout).Should().BeTrue("the parked query reads the caller data stream");
                    reading.Join(Timeout).Should().BeTrue("Dispose inside the data read returns without waiting");
                    disposeReturned.Should().BeTrue();

                    // The caller treats the database as released: reopen and commit only into the WAL.
                    using (var fresh = new LiteEngine(Settings()))
                    {
                        fresh.Pragma("CHECKPOINT", 0);
                        fresh.Insert("b", new[] { new BsonDocument { ["_id"] = 3 } }, BsonAutoId.Int32).Should().Be(1);
                    }
                    new FileInfo(log).Length.Should().BeGreaterThan(0);
                }
                finally
                {
                    release.Set();
                    failing?.Join(Timeout).Should().BeTrue();
                    stale.Dispose();
                }

                for (var round = 0; round < 2; round++)
                {
                    using var engine = new LiteEngine(Settings());
                    var ids = new List<int>();
                    using (var reader = engine.Query("b", new Query()))
                    {
                        while (reader.Read()) ids.Add(reader.Current["_id"].AsInt32);
                    }

                    ids.Should().BeEquivalentTo(new[] { 1, 2, 3 }, "the stale teardown must keep the WAL holding the acknowledged row");
                }
            }
            finally
            {
                if (File.Exists(log)) File.Delete(log);
            }
        }

        private static Action PauseOnce(ManualResetEventSlim reached, ManualResetEventSlim release)
        {
            var paused = 0;
            return () =>
            {
                if (Interlocked.Exchange(ref paused, 1) != 0) return;
                reached.Set();
                release.Wait(Timeout).Should().BeTrue();
            };
        }

        private static Thread Background(Action action)
        {
            var thread = new Thread(() =>
            {
                try { action(); }
                catch (Exception) { /* the engine was closed under this operation */ }
            }) { IsBackground = true };
            thread.Start();
            return thread;
        }

        private static bool IsDisposed(LiteEngine engine)
        {
            var field = typeof(LiteEngine).GetField("_state", BindingFlags.NonPublic | BindingFlags.Instance);
            return ((EngineState)field.GetValue(engine)).Disposed;
        }

        private sealed class CallbackStream : MemoryStream
        {
            public Action OnWrite;
            public Action OnRead;

            public override int Read(byte[] buffer, int offset, int count)
            {
                OnRead?.Invoke();
                return base.Read(buffer, offset, count);
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                OnWrite?.Invoke();
                base.Write(buffer, offset, count);
            }
        }

        /// <summary>The insert that takes this document fails in its next page read. An error of the source itself stops nothing.</summary>
        private static IEnumerable<BsonDocument> FailingDocuments(LiteEngine engine)
        {
            var thread = Environment.CurrentManagedThreadId;
            engine.SimulateDiskReadFail = _ =>
            {
                if (Environment.CurrentManagedThreadId == thread) throw new IOException("injected I/O failure");
            };
            yield return new BsonDocument { ["_id"] = 99 };
        }
    }
#endif
}
