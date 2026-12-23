using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Most reads are short, so a conversion gives the open ones up to one second before it refuses. In
    /// 5.0.21 such reads never failed a writer. The writer waits in turns: between them it holds nothing,
    /// so that a reader which needs a second read before it can end gets it.
    /// </summary>
    public partial class LegacyConversionOpenReader_Tests
    {
        [Theory]
        [InlineData(Mode.DefaultShared, null, 1)]
        [InlineData(Mode.DefaultShared, null, 4)]
        [InlineData(Mode.DefaultShared, "wal-secret", 4)]
        [InlineData(Mode.TwoFileShared, null, 1)]
        [InlineData(Mode.TwoFileShared, null, 4)]
        [InlineData(Mode.TwoFileShared, "wal-secret", 4)]
        public void Short_reads_do_not_refuse_the_first_write(Mode mode, string password, int threads)
        {
            for (var attempt = 0; attempt < (mode == Mode.TwoFileShared ? 4 : 10); attempt++)
            {
                using var file = Extract(password, withLog: true, out _, out _);
                using var reading = new LiteDatabase(Connection(file.Filename, password, mode, readOnly: true));
                using var stop = new CancellationTokenSource();
                using var warm = new CountdownEvent(threads);
                var readers = Enumerable.Range(0, threads).Select(reader => Task.Factory.StartNew(() =>
                {
                    for (var read = 0; !stop.IsCancellationRequested; read++)
                    {
                        var skip = (read * 37 + reader * 101) % (Rows - 20);
                        reading.GetCollection("rows").Find(Query.All(), skip, 20).Count().Should().Be(20);
                        if (read == 2) warm.Signal();
                    }
                }, TaskCreationOptions.LongRunning)).ToArray();
                try
                {
                    warm.Wait(TimeSpan.FromMinutes(1)).Should().BeTrue();
                    Run(false, () => InsertOther(file.Filename, password, mode)).Should().BeNull();
                }
                finally { stop.Cancel(); }
                Task.WaitAll(readers);
                reading.GetCollection("rows").Count().Should().Be(Rows);
                reading.GetCollection("other").Count().Should().Be(1);
            }
        }

        /// <summary>The waiting writer keeps no lock that a reader needs to read on, to finish or to close.</summary>
        [Theory]
        [InlineData(Mode.DefaultShared, null, false, false)]
        [InlineData(Mode.DefaultShared, null, false, true)]
        [InlineData(Mode.DefaultShared, "wal-secret", false, false)]
        [InlineData(Mode.DefaultShared, null, true, false)]
        [InlineData(Mode.DefaultShared, null, true, true)]
        [InlineData(Mode.TwoFileShared, null, false, false)]
        [InlineData(Mode.TwoFileShared, null, false, true)]
        [InlineData(Mode.TwoFileShared, "wal-secret", false, false)]
        [InlineData(Mode.TwoFileShared, null, true, false)]
        [InlineData(Mode.TwoFileShared, null, true, true)]
        public void A_reader_that_ends_during_the_wait_lets_the_writer_convert(Mode mode, string password, bool ofTheWriter, bool abandon)
        {
            using var file = Extract(password, withLog: true, out var data, out var log);
            using var reading = new LiteDatabase(Connection(file.Filename, password, mode, readOnly: true));
            reading.GetCollection("rows").Count().Should().Be(Rows);
            using var waits = new Waits();
            using var writing = waits.Open(file.Filename, password, mode);
            var rows = (ofTheWriter ? writing : reading).GetCollection("rows").FindAll().GetEnumerator();
            rows.MoveNext().Should().BeTrue();
            // A writable open converts the file. In two-file Shared every call is an open, so this read on the
            // writable connection has done it. In one-file Shared the other connection prevents it.
            var converted = ofTheWriter && !IsOneFile(mode);
            if (converted) Read(file.Filename).Should().NotEqual(data, "the read opened the file for writing");
            else Read(file.Filename).Should().Equal(data, "a read next to an open connection converts nothing");

            Exception failure = null;
            var writer = new Thread(() => failure = Record.Exception(() =>
                writing.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 }))) { IsBackground = true };
            writer.Start();
            if (converted)
            {
                writer.Join(TimeSpan.FromMinutes(1)).Should().BeTrue();
                waits.Count.Should().Be(0, "a converted file has nothing to wait for");
            }
            else
            {
                waits.Started();
                Read(file.Filename).Should().Equal(data);
                Read(FileHelper.GetLogFile(file.Filename)).Should().Equal(log);
            }
            if (!abandon) Finish(rows).Should().Equal(Enumerable.Range(1, Rows));
            rows.Dispose();

            writer.Join(TimeSpan.FromMinutes(1)).Should().BeTrue();
            failure.Should().BeNull();
            foreach (var db in new[] { reading, writing })
            {
                db.GetCollection("rows").Count().Should().Be(Rows);
                db.GetCollection("other").Count().Should().Be(1);
            }
        }

        /// <summary>
        /// Reads that keep starting cannot keep the writer waiting: one that starts during a turn is answered
        /// after it. In two-file Shared a connection that has read before would otherwise start it at once,
        /// from its cached snapshot.
        /// </summary>
        [Theory]
        [InlineData(Mode.DefaultShared, null)]
        [InlineData(Mode.TwoFileShared, null)]
        [InlineData(Mode.TwoFileShared, "wal-secret")]
        public void A_read_that_starts_during_a_turn_is_answered_after_it(Mode mode, string password)
        {
            using var file = Extract(password, withLog: true, out _, out _);
            using var reading = new LiteDatabase(Connection(file.Filename, password, mode, readOnly: true));
            for (var read = 0; read < 4; read++) reading.GetCollection("rows").Count().Should().Be(Rows);
            var rows = reading.GetCollection("rows").FindAll().GetEnumerator();
            rows.MoveNext().Should().BeTrue();
            Task<int> late = null;
            var answered = false;
            using var waits = new Waits();
            // Runs once, on the writer's thread and inside its turn.
            waits.First = () =>
            {
                late = Task.Factory.StartNew(() => reading.GetCollection("rows").Count(), TaskCreationOptions.LongRunning);
                answered = late.Wait(300);
            };
            using var writing = waits.Open(file.Filename, password, mode);
            var writer = Task.Factory.StartNew(() => writing.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 }), TaskCreationOptions.LongRunning);
            waits.Started();
            Finish(rows).Should().Equal(Enumerable.Range(1, Rows));
            rows.Dispose();

            writer.Wait(TimeSpan.FromMinutes(1)).Should().BeTrue();
            answered.Should().BeFalse("the writer holds back new reads during its turn");
            late.Wait(TimeSpan.FromMinutes(1)).Should().BeTrue();
            late.Result.Should().Be(Rows);
            reading.GetCollection("other").Count().Should().Be(1);
        }

        /// <summary>
        /// Loops over one result that read again for its rows, on the same or on a second connection. The inner
        /// read needs the mutex that the waiting writer uses, and the outer result cannot end before it.
        /// </summary>
        [Theory]
        [InlineData(Mode.DefaultShared, null, 1, false)]
        [InlineData(Mode.DefaultShared, null, 1, true)]
        [InlineData(Mode.DefaultShared, null, 4, false)]
        [InlineData(Mode.DefaultShared, "wal-secret", 4, true)]
        [InlineData(Mode.TwoFileShared, null, 1, false)]
        [InlineData(Mode.TwoFileShared, null, 1, true)]
        [InlineData(Mode.TwoFileShared, null, 4, false)]
        [InlineData(Mode.TwoFileShared, "wal-secret", 4, true)]
        public void A_reader_that_reads_again_before_it_ends_lets_the_writer_convert(Mode mode, string password, int loops, bool secondConnection)
        {
            using var file = Extract(password, withLog: true, out _, out _);
            using var reading = new LiteDatabase(Connection(file.Filename, password, mode, readOnly: true));
            using var other = secondConnection ? new LiteDatabase(Connection(file.Filename, password, mode, readOnly: true)) : null;
            using var waits = new Waits();
            using var writing = waits.Open(file.Filename, password, mode);
            // Repeated reads of a two-file connection first create its coordination files, which takes as long as the disk needs.
            foreach (var db in new[] { reading, other })
                for (var read = 0; read < 3; read++) db?.GetCollection("rows").Count().Should().Be(Rows);
            using var open = new CountdownEvent(loops);
            var readers = Enumerable.Range(0, loops).Select(_ => Task.Factory.StartNew(() =>
            {
                using var rows = reading.GetCollection("rows").FindAll().GetEnumerator();
                rows.MoveNext().Should().BeTrue();
                open.Signal();
                waits.Started();
                for (var id = 1; id <= 2; id++)
                    (other ?? reading).GetCollection("rows").FindById(id)["value"].AsInt32.Should().Be(id * 7);
                Finish(rows).Should().Equal(Enumerable.Range(1, Rows));
            }, TaskCreationOptions.LongRunning)).ToArray();
            open.Wait(TimeSpan.FromMinutes(1)).Should().BeTrue();

            Run(false, () => writing.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 })).Should().BeNull();
            Task.WaitAll(readers, TimeSpan.FromMinutes(1)).Should().BeTrue();
            reading.GetCollection("rows").Count().Should().Be(Rows);
            reading.GetCollection("other").Count().Should().Be(1);
        }

        /// <summary>
        /// Such loops without any pause may keep the writer out, which is documented. Then it is refused as
        /// always, nothing changes, no read fails, and the write succeeds once the loops stop.
        /// </summary>
        [Theory]
        [InlineData(Mode.DefaultShared, 1)]
        [InlineData(Mode.DefaultShared, 4)]
        [InlineData(Mode.TwoFileShared, 1)]
        [InlineData(Mode.TwoFileShared, 4)]
        public void Endless_loops_that_read_again_are_never_harmed(Mode mode, int loops)
        {
            using var file = Extract(null, withLog: true, out var data, out var log);
            using var reading = new LiteDatabase(Connection(file.Filename, null, mode, readOnly: true));
            using var stop = new CancellationTokenSource();
            using var warm = new CountdownEvent(loops);
            var readers = Enumerable.Range(0, loops).Select(_ => Task.Factory.StartNew(() =>
            {
                for (var loop = 0; loop < 2 || !stop.IsCancellationRequested; loop++)
                {
                    var next = 0;
                    foreach (var row in reading.GetCollection("rows").FindAll())
                    {
                        row["_id"].AsInt32.Should().Be(++next);
                        if (next % 40 == 0) reading.GetCollection("rows").FindById(next)["value"].AsInt32.Should().Be(next * 7);
                    }
                    next.Should().Be(Rows);
                    if (loop == 1) warm.Signal();
                }
            }, TaskCreationOptions.LongRunning)).ToArray();
            Exception refused;
            try
            {
                warm.Wait(TimeSpan.FromMinutes(1)).Should().BeTrue();
                // Open until the files are compared: its Dispose may convert the file, if it meets no result.
                using var writing = new LiteDatabase(Connection(file.Filename, null, mode, readOnly: false));
                refused = Run(false, () => writing.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 }));
                if (refused != null)
                {
                    refused.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.LOCK_TIMEOUT);
                    Read(file.Filename).Should().Equal(data);
                    Read(FileHelper.GetLogFile(file.Filename)).Should().Equal(log);
                }
            }
            finally { stop.Cancel(); }
            Task.WaitAll(readers, TimeSpan.FromMinutes(1)).Should().BeTrue();
            if (refused != null) InsertOther(file.Filename, null, mode);
            reading.GetCollection("rows").Count().Should().Be(Rows);
            reading.GetCollection("other").Count().Should().Be(1);
        }

        /// <summary>
        /// Several writers wait at once. The first one converts the file between two turns of the others, which
        /// must then see the file as it is: converted, written to, and in two-file Shared also rebuilt. The
        /// result stays open until all of them have met it. On a slow machine that is more than the second one
        /// writer waits; then it must have been refused for that reason, and its write works afterwards.
        /// </summary>
        [Theory]
        [InlineData(Mode.DefaultShared, null)]
        [InlineData(Mode.DefaultShared, "wal-secret")]
        [InlineData(Mode.TwoFileShared, null)]
        [InlineData(Mode.TwoFileShared, "wal-secret")]
        public void Waiting_writers_start_again_from_the_file_as_it_is(Mode mode, string password)
        {
            using var file = Extract(password, withLog: true, out _, out _);
            using var reading = new LiteDatabase(Connection(file.Filename, password, mode, readOnly: true));
            using var waits = new Waits(writers: 5);
            var rows = reading.GetCollection("rows").FindAll().GetEnumerator();
            rows.MoveNext().Should().BeTrue();
            using var ended = new ManualResetEventSlim();
            var end = 0L;
            var writers = Enumerable.Range(1, 5).Select(id => Task.Factory.StartNew(() =>
            {
                using var writing = waits.Open(file.Filename, password, mode);
                void Write()
                {
                    if (id == 5 && mode == Mode.TwoFileShared) writing.Rebuild(new RebuildOptions { Password = password });
                    else if (id == 5) writing.Checkpoint();
                    else writing.GetCollection("other").Insert(new BsonDocument { ["_id"] = id });
                }
                try { Write(); }
                catch (LiteException refused) when (refused.ErrorCode == LiteException.LOCK_TIMEOUT)
                {
                    ended.Wait(TimeSpan.FromMinutes(1)).Should().BeTrue();
                    // The last look at the readers comes almost a second after the first.
                    TimeSpan.FromSeconds((end - waits.FirstOf(writing)) / (double)Stopwatch.Frequency)
                        .Should().BeGreaterThan(TimeSpan.FromMilliseconds(800), "only a result that stays open refuses a writer");
                    Write();
                }
            }, TaskCreationOptions.LongRunning)).ToArray();
            waits.Started();
            Finish(rows).Should().Equal(Enumerable.Range(1, Rows));
            rows.Dispose();
            end = Stopwatch.GetTimestamp();
            ended.Set();

            Task.WaitAll(writers, TimeSpan.FromMinutes(1)).Should().BeTrue();
            reading.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(Enumerable.Range(1, Rows));
            reading.GetCollection("other").Count().Should().Be(4);
        }

        /// <summary>
        /// The wait is part of the call's TIMEOUT: a call that used it up elsewhere looks once and refuses. A call that
        /// starts with nothing left may not even get so far: its connection's own last release of the mutex runs
        /// on another thread and can still be under way. That is the same refusal by the same TIMEOUT.
        /// </summary>
        [Theory]
        [InlineData(Mode.DefaultShared)]
        [InlineData(Mode.TwoFileShared)]
        public void The_wait_for_readers_counts_toward_the_timeout_of_the_call(Mode mode)
        {
            using var file = Extract(null, withLog: true, out _, out _);
            using var reading = new LiteDatabase(Connection(file.Filename, null, mode, readOnly: true));
            using var rows = reading.GetCollection("rows").FindAll().GetEnumerator();
            rows.MoveNext().Should().BeTrue();
            using var waits = new Waits();
            using var writing = waits.Open(file.Filename, null, mode);
            void Refused(bool spent = false)
            {
                var refused = Record.Exception(() => writing.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 }))
                    .Should().BeOfType<LiteException>().Which;
                refused.ErrorCode.Should().Be(LiteException.LOCK_TIMEOUT);
                if (!spent || !refused.Message.StartsWith("Database lock timeout when entering in Shared local owner mode after 00:00:00", StringComparison.Ordinal))
                    refused.Message.Should().StartWith("Cannot convert");
            }

            // A call inside another scope of this thread shares its budget.
            using (new TransactionWaitBudget(TimeSpan.FromMinutes(5)))
            {
                Refused();
                waits.Count.Should().BePositive();
                // Each look at the readers is followed by a sleep of a millisecond or more.
                (TimeSpan.FromMinutes(5) - TransactionWaitBudget.Remaining(TimeSpan.Zero)).Should().BeGreaterThan(TimeSpan.FromMilliseconds(waits.Count / 2));
            }
            waits.Count = 0;
            using (new TransactionWaitBudget(TimeSpan.Zero)) Refused(spent: true);
            waits.Count.Should().Be(0, "nothing is left of the TIMEOUT");
            using (new TransactionWaitBudget(TimeSpan.FromMinutes(5)))
            {
                // The file says 60 s, which this call has spent; it learns that only when it reads the header.
                TransactionWaitBudget.Charge(TimeSpan.FromSeconds(60));
                Refused();
            }
            waits.Count.Should().Be(0, "nothing is left of the TIMEOUT of the file");
        }

        /// <summary>
        /// After a refusal the connection closes at once and the reads of others go on as before, in two-file
        /// Shared from their cached snapshots, which do not need the mutex.
        /// </summary>
        [Theory]
        [InlineData(Mode.DefaultShared)]
        [InlineData(Mode.TwoFileShared)]
        public void A_refusal_leaves_no_wait_and_no_fence_behind(Mode mode)
        {
            using var file = Extract(null, withLog: true, out _, out _);
            using var reading = new LiteDatabase(Connection(file.Filename, null, mode, readOnly: true));
            // The fence is in the coordination page, which the second read of a connection creates.
            for (var read = 0; read < 4; read++) reading.GetCollection("rows").Count().Should().Be(Rows);
            using var rows = reading.GetCollection("rows").FindAll().GetEnumerator();
            rows.MoveNext().Should().BeTrue();
            using var waits = new Waits();
            using (var writing = waits.Open(file.Filename, null, mode))
            {
                Run(false, () => writing.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 })).Should().BeOfType<LiteException>();
                waits.Count.Should().BePositive();
                waits.Count = 0;
            }
            waits.Count.Should().Be(0, "Dispose has nothing to convert the file for");

            for (var read = 0; read < 4; read++) reading.GetCollection("rows").Count().Should().Be(Rows);
            if (mode == Mode.TwoFileShared && UsesCachedSnapshots)
            {
                using var owner = new LiteDatabase(Connection(file.Filename, null, mode, readOnly: true));
                using var transaction = owner.BeginTransaction();
                transaction.GetCollection("rows").Count().Should().Be(Rows);
                var cached = Task.Factory.StartNew(() => reading.GetCollection("rows").Count(), TaskCreationOptions.LongRunning);
                cached.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue("a cached read does not wait for the owner of the mutex");
                cached.Result.Should().Be(Rows);
            }
            Finish(rows).Should().Equal(Enumerable.Range(1, Rows));
        }

#if NET8_0_OR_GREATER
        private const bool UsesCachedSnapshots = true;
#else
        private const bool UsesCachedSnapshots = false;
#endif

        /// <summary>Default Shared is one-file only where the platform has it: .NET 8 or later, 64-bit.</summary>
        private static bool IsOneFile(Mode mode) => Connection("any.db", null, mode, readOnly: false).SharedOneFile;

        /// <summary>Writable connections that report when their open waits for a reader.</summary>
        private sealed class Waits : IDisposable
        {
            private readonly CountdownEvent _started;
            private readonly ConcurrentDictionary<LiteDatabase, long> _seen = new ConcurrentDictionary<LiteDatabase, long>();
            internal int Count;
            internal Action First;

            internal Waits(int writers = 1) => _started = new CountdownEvent(writers);

            internal LiteDatabase Open(string filename, string password, Mode mode)
            {
                LiteDatabase db = null;
                db = new LiteDatabase(Connection(filename, password, mode, readOnly: false).CreateEngine(settings =>
                    settings.CheckpointStage = stage =>
                    {
                        if (stage != "conversion-wait") return;
                        Interlocked.Increment(ref Count);
                        if (!_seen.TryAdd(db, Stopwatch.GetTimestamp())) return;
                        First?.Invoke();
                        _started.Signal();
                    }));
                return db;
            }

            /// <summary>When this connection met a reader for the first time.</summary>
            internal long FirstOf(LiteDatabase db) => _seen[db];

            internal void Started() => _started.Wait(TimeSpan.FromMinutes(1)).Should().BeTrue("every writer meets the open reader");

            public void Dispose() => _started.Dispose();
        }
    }
}
