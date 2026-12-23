using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Most reads are short, so a conversion gives the open ones up to one second
    /// before it refuses. In 5.0.21 such reads never failed a writer.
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
        public void A_reader_that_ends_during_the_wait_lets_the_writer_convert(Mode mode, string password, bool ofTheWriter, bool abandon)
        {
            using var file = Extract(password, withLog: true, out var data, out var log);
            using var reading = new LiteDatabase(Connection(file.Filename, password, mode, readOnly: true));
            reading.GetCollection("rows").Count().Should().Be(Rows);
            using var writing = new LiteDatabase(Connection(file.Filename, password, mode, readOnly: false));
            var rows = (ofTheWriter ? writing : reading).GetCollection("rows").FindAll().GetEnumerator();
            rows.MoveNext().Should().BeTrue();
            Read(file.Filename).Should().Equal(data, "a read next to an open connection converts nothing");

            Exception failure = null;
            var writer = new Thread(() => failure = Record.Exception(() =>
                writing.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 }))) { IsBackground = true };
            writer.Start();
            Thread.Sleep(200);
            Read(file.Filename).Should().Equal(data);
            Read(FileHelper.GetLogFile(file.Filename)).Should().Equal(log);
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
        /// Reads that keep starting cannot keep the writer waiting: one that starts during the wait comes
        /// after the writer. In two-file Shared a connection that has read before would otherwise start it
        /// at once, from its cached snapshot.
        /// </summary>
        [Theory]
        [InlineData(Mode.DefaultShared, null)]
        [InlineData(Mode.TwoFileShared, null)]
        [InlineData(Mode.TwoFileShared, "wal-secret")]
        public void A_read_that_starts_during_the_wait_comes_after_the_writer(Mode mode, string password)
        {
            using var file = Extract(password, withLog: true, out _, out _);
            using var reading = new LiteDatabase(Connection(file.Filename, password, mode, readOnly: true));
            for (var read = 0; read < 4; read++) reading.GetCollection("rows").Count().Should().Be(Rows);
            using var rows = reading.GetCollection("rows").FindAll().GetEnumerator();
            rows.MoveNext().Should().BeTrue();

            var writer = Task.Factory.StartNew(() => InsertOther(file.Filename, password, mode), TaskCreationOptions.LongRunning);
            Thread.Sleep(200);
            var late = Task.Factory.StartNew(() => reading.GetCollection("other").Count(), TaskCreationOptions.LongRunning);
            late.Wait(200).Should().BeFalse("the writer is first");
            Finish(rows).Should().Equal(Enumerable.Range(1, Rows));
            rows.Dispose();

            writer.Wait(TimeSpan.FromMinutes(1)).Should().BeTrue();
            late.Wait(TimeSpan.FromMinutes(1)).Should().BeTrue();
            late.Result.Should().Be(1);
        }
    }
}
