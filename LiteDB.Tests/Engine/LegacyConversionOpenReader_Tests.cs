using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Regressions;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// The first writable open converts a LiteDB 5.x file and empties its log. Another connection of the
    /// same process may still read rows from that log, which being the only process does not exclude. The
    /// fixture's 400 rows are in the log only, and a reader fetches them page by page: 100 per batch.
    /// </summary>
    public partial class LegacyConversionOpenReader_Tests
    {
        private const int Rows = 400;
        private const string Fixture = "LegacyWalLarge_5_0_21.zip";

        /// <summary>DefaultShared is one-file Shared on .NET 8+ where the platform supports it.</summary>
        public enum Mode { DefaultShared, TwoFileShared, OneFileShared, Direct }

        [Theory]
        [InlineData(Mode.DefaultShared, null, true)]
        [InlineData(Mode.DefaultShared, null, false)]
        [InlineData(Mode.DefaultShared, "wal-secret", true)]
        [InlineData(Mode.DefaultShared, "wal-secret", false)]
        [InlineData(Mode.TwoFileShared, null, true)]
        [InlineData(Mode.TwoFileShared, null, false)]
        [InlineData(Mode.TwoFileShared, "wal-secret", true)]
        [InlineData(Mode.TwoFileShared, "wal-secret", false)]
        public void A_writable_open_is_refused_until_the_open_reader_is_done(Mode mode, string password, bool sameThread)
        {
            using var file = Extract(password, withLog: true, out var data, out var log);
            using var reading = new LiteDatabase(Connection(file.Filename, password, mode, readOnly: true));
            using (var rows = reading.GetCollection("rows").FindAll().GetEnumerator())
            {
                rows.MoveNext().Should().BeTrue();
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    // The writer gives short reads up to one second to finish. This one stays open, on the
                    // same thread it even has to; the timeout of the database is 60 s.
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var refused = Run(sameThread, () => InsertOther(file.Filename, password, mode));
                    clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30), "the wait for a reader is bounded");
                    var error = refused.Should().BeOfType<LiteException>().Which;
                    error.ErrorCode.Should().Be(LiteException.LOCK_TIMEOUT);
                    error.Message.Should().StartWith("Cannot convert this legacy database").And.Contain("open results of this process");
                    Read(file.Filename).Should().Equal(data, "a refused conversion changes neither file");
                    Read(FileHelper.GetLogFile(file.Filename)).Should().Equal(log);
                }
                Finish(rows).Should().Equal(Enumerable.Range(1, Rows), "the refused writer must not disturb the reader");
            }
            // The connection may stay open and may have read a moment ago: only an open result counts.
            reading.GetCollection("rows").Count().Should().Be(Rows);
            Run(sameThread, () => InsertOther(file.Filename, password, mode)).Should().BeNull();
            reading.GetCollection("rows").Count().Should().Be(Rows);
            reading.GetCollection("other").Count().Should().Be(1);
        }

        /// <summary>A transaction owns the write mutex, so a writer on another thread waits for it and then converts.</summary>
        [Theory]
        [InlineData(Mode.DefaultShared, null)]
        [InlineData(Mode.DefaultShared, "wal-secret")]
        [InlineData(Mode.TwoFileShared, null)]
        public void A_writable_open_waits_for_an_open_transaction_and_then_converts(Mode mode, string password)
        {
            using var file = Extract(password, withLog: true, out var data, out var log);
            using var reading = new LiteDatabase(Connection(file.Filename, password, mode, readOnly: true));
            Task<Exception> writer;
            using (var transaction = reading.BeginTransaction())
            {
                using var rows = transaction.GetCollection("rows").FindAll().GetEnumerator();
                rows.MoveNext().Should().BeTrue();
                writer = Task.Run(() => Record.Exception(() => InsertOther(file.Filename, password, mode)));
                Thread.Sleep(200);
                writer.IsCompleted.Should().BeFalse("the transaction is still open");
                Read(file.Filename).Should().Equal(data);
                Read(FileHelper.GetLogFile(file.Filename)).Should().Equal(log);
                Finish(rows).Should().Equal(Enumerable.Range(1, Rows));
            }
            writer.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            writer.Result.Should().BeNull();
            reading.GetCollection("rows").Count().Should().Be(Rows);
            reading.GetCollection("other").Count().Should().Be(1);
        }

        /// <summary>In Direct mode one process opens a file with one access only, which protects the reader too.</summary>
        [Theory]
        [InlineData(null)]
        [InlineData("wal-secret")]
        public void Direct_mode_keeps_the_reader_as_well(string password) => OneAccessPerProcessKeepsTheReader(Mode.Direct, password);

#if NET8_0_OR_GREATER
        [OneFileTheory]
        [InlineData(null)]
        [InlineData("wal-secret")]
        public void Explicit_one_file_shared_mode_keeps_the_reader_as_well(string password)
        {
            foreach (var sameThread in new[] { true, false })
                this.A_writable_open_is_refused_until_the_open_reader_is_done(Mode.OneFileShared, password, sameThread);
        }
#endif

        private static void OneAccessPerProcessKeepsTheReader(Mode mode, string password)
        {
            using var file = Extract(password, withLog: true, out var data, out var log);
            using (var reading = new LiteDatabase(Connection(file.Filename, password, mode, readOnly: true)))
            using (var rows = reading.GetCollection("rows").FindAll().GetEnumerator())
            {
                rows.MoveNext().Should().BeTrue();
                foreach (var sameThread in new[] { true, false })
                    Run(sameThread, () => InsertOther(file.Filename, password, mode)).Should().BeOfType<InvalidOperationException>();
                Read(file.Filename).Should().Equal(data);
                Read(FileHelper.GetLogFile(file.Filename)).Should().Equal(log);
                Finish(rows).Should().Equal(Enumerable.Range(1, Rows));
            }
            InsertOther(file.Filename, password, mode);
            using var reopened = new LiteDatabase(Connection(file.Filename, password, mode, readOnly: false));
            reopened.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(Enumerable.Range(1, Rows));
        }

        /// <summary>
        /// With an empty log there is nothing a conversion could take from a reader, so it runs as in 5.x:
        /// the reader keeps its snapshot of the data file while the writer converts, changes and checkpoints it.
        /// </summary>
        [Theory]
        [InlineData(Mode.DefaultShared, null, true)]
        [InlineData(Mode.DefaultShared, null, false)]
        [InlineData(Mode.DefaultShared, "wal-secret", true)]
        [InlineData(Mode.TwoFileShared, null, true)]
        public void An_open_reader_keeps_its_snapshot_when_a_file_without_a_log_is_converted(Mode mode, string password, bool sameThread)
        {
            using var file = Extract(password, withLog: false, out _, out _);
            using var reading = new LiteDatabase(Connection(file.Filename, password, mode, readOnly: true));
            using (var rows = reading.GetCollection("rows").FindAll().GetEnumerator())
            {
                rows.MoveNext().Should().BeTrue();
                Run(sameThread, () =>
                {
                    using var writing = new LiteDatabase(Connection(file.Filename, password, mode, readOnly: false));
                    var target = writing.GetCollection("rows");
                    target.DeleteMany("_id > 200").Should().Be(Rows - 200);
                    target.Insert(Enumerable.Range(1000, 300).Select(id =>
                        new BsonDocument { ["_id"] = id, ["value"] = -id, ["pad"] = new string('y', 1000) }));
                    writing.Checkpoint();
                }).Should().BeNull();
                Finish(rows).Should().Equal(Enumerable.Range(1, Rows), "the reader sees the state it started from");
            }
            reading.GetCollection("rows").Count().Should().Be(500);
        }

        // Without a log: the same rows after the checkpoint of a clean close by 5.0.21.
        private static TempFile Extract(string password, bool withLog, out byte[] data, out byte[] log)
        {
            var prefix = (withLog ? "" : "closed-") + (password == null ? "plain" : "encrypted");
            data = ConvertedWalFiles.Entry(Fixture, prefix + ".db");
            log = withLog ? ConvertedWalFiles.Entry(Fixture, prefix + "-log.db") : null;
            var file = new TempFile();
            File.WriteAllBytes(file.Filename, data);
            if (withLog) File.WriteAllBytes(FileHelper.GetLogFile(file.Filename), log);
            return file;
        }

        private static ConnectionString Connection(string filename, string password, Mode mode, bool readOnly)
        {
            var connection = new ConnectionString
            {
                Filename = filename, Password = password, ReadOnly = readOnly,
                Connection = mode == Mode.Direct ? ConnectionType.Direct : ConnectionType.Shared
            };
            if (mode == Mode.TwoFileShared) connection.SharedOneFile = false;
            if (mode == Mode.OneFileShared) connection.SharedOneFile = true;
            return connection;
        }

        private static void InsertOther(string filename, string password, Mode mode)
        {
            using var db = new LiteDatabase(Connection(filename, password, mode, readOnly: false));
            db.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 });
        }

        private static List<int> Finish(IEnumerator<BsonDocument> rows)
        {
            var ids = new List<int>();
            do
            {
                var id = rows.Current["_id"].AsInt32;
                rows.Current["value"].AsInt32.Should().Be(id * 7);
                rows.Current["pad"].AsString.Should().Be(new string('x', 1000));
                ids.Add(id);
            }
            while (rows.MoveNext());
            return ids;
        }

        private static Exception Run(bool sameThread, Action action)
        {
            if (sameThread) return Record.Exception(action);
            Exception failure = null;
            var thread = new Thread(() => failure = Record.Exception(action)) { IsBackground = true };
            thread.Start();
            thread.Join(TimeSpan.FromMinutes(2)).Should().BeTrue();
            return failure;
        }

        private static byte[] Read(string filename)
        {
            using var stream = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            return bytes.ToArray();
        }
    }
}
