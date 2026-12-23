using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
#if NET8_0_OR_GREATER
using LiteDB.Client.Shared;
using LiteDB.Internals;
#endif
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>What the turns of a waiting writer mean for others, and which refusals have none.</summary>
    public partial class LegacyConversionOpenReader_Tests
    {
        /// <summary>
        /// A read that starts inside a turn of the writer is answered soon after that turn, not at the end of the
        /// whole wait of a second. The best of a few attempts counts: a slow machine can only make a read slower.
        /// </summary>
        [Theory]
        [InlineData(Mode.DefaultShared)]
        [InlineData(Mode.TwoFileShared)]
        public void A_read_inside_a_loop_is_answered_long_before_the_wait_is_over(Mode mode)
        {
            var fastest = TimeSpan.MaxValue;
            for (var attempt = 0; attempt < 5 && fastest > TimeSpan.FromMilliseconds(700); attempt++)
            {
                using var file = Extract(null, withLog: true, out _, out _);
                using var reading = new LiteDatabase(Connection(file.Filename, null, mode, readOnly: true));
                for (var read = 0; read < 3; read++) reading.GetCollection("rows").Count().Should().Be(Rows);
                using var rows = reading.GetCollection("rows").FindAll().GetEnumerator();
                rows.MoveNext().Should().BeTrue();
                using var waits = new Waits();
                Task<TimeSpan> inner = null;
                // Runs once, on the writer's thread and at the start of its first turn. The outer result stays
                // open until the inner read is done, so that the writer has to go on waiting.
                waits.First = () =>
                {
                    using var started = new ManualResetEventSlim();
                    inner = Task.Factory.StartNew(() =>
                    {
                        started.Set();
                        var clock = Stopwatch.StartNew();
                        reading.GetCollection("rows").FindById(1)["value"].AsInt32.Should().Be(7);
                        return clock.Elapsed;
                    }, TaskCreationOptions.LongRunning);
                    started.Wait(TimeSpan.FromMinutes(1)).Should().BeTrue();
                };
                using var writing = waits.Open(file.Filename, null, mode);
                var writer = Task.Factory.StartNew(() => Record.Exception(() =>
                    writing.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 })), TaskCreationOptions.LongRunning);
                waits.Started();
                inner.Wait(TimeSpan.FromMinutes(1)).Should().BeTrue();
                if (inner.Result < fastest) fastest = inner.Result;
                Finish(rows).Should().Equal(Enumerable.Range(1, Rows));
                rows.Dispose();
                writer.Wait(TimeSpan.FromMinutes(1)).Should().BeTrue();
                // Only a slow attempt can end with a refusal.
                if (writer.Result != null) writer.Result.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.LOCK_TIMEOUT);
            }
            fastest.Should().BeLessThan(TimeSpan.FromMilliseconds(700), "a turn is short, and between two turns the writer holds nothing");
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// One-file Shared converts only alone. Another process that is attached is no short read: the call is
        /// refused at its first open and does not start again.
        /// </summary>
        [OneFileFact]
        public async Task Another_attached_process_refuses_the_first_write_at_once()
        {
            using var file = Extract(null, withLog: true, out var data, out var log);
            // Without this one the writable connection is refused when it opens, before any call.
            using var reading = new LiteDatabase(Connection(file.Filename, null, Mode.DefaultShared, readOnly: true));
            reading.GetCollection("rows").Count().Should().Be(Rows);
            using (var other = new MvccProcess("legacy-readonly-attach", file.Filename, null))
            {
                await other.Expect("ready");
                var opens = 0;
                var engine = (SharedConnectionLease)Connection(file.Filename, null, Mode.DefaultShared, readOnly: false).CreateEngine();
                engine.Engine.CoordinationStage = stage => { if (stage == "opening") opens++; };
                using (var writing = new LiteDatabase(engine))
                {
                    var refused = Record.Exception(() => writing.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 }));
                    refused.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.LOCK_TIMEOUT);
                    refused.Message.Should().StartWith("Cannot convert");
                    opens.Should().Be(1, "only an open result can end within the wait");
                }
                Read(file.Filename).Should().Equal(data);
                Read(FileHelper.GetLogFile(file.Filename)).Should().Equal(log);
                await other.Finish(release: true);
            }
            InsertOther(file.Filename, null, Mode.DefaultShared);
        }

        /// <summary>
        /// The end of a last result cleans up the log that writes beside it have left. Nothing was written to a file
        /// that is still as 5.x left it, so a caller that only reads neither converts it nor gets the refusal of
        /// that after its last row.
        /// </summary>
        [OneFileTheory]
        [InlineData(null, -1)]
        [InlineData("wal-secret", -1)]
        [InlineData("wal-secret", 8192)] // 5.x stopped after a checkpoint: an encrypted log keeps its salt page
        [InlineData("wal-secret", 1)] // or while it wrote that page
        [InlineData(null, 100)] // or its first page
        public async Task A_finished_read_does_not_fail_because_another_process_is_attached(string password, int logLength)
        {
            using var file = Extract(password, withLog: true, out var data, out var log);
            if (logLength >= 0)
            {
                using var closed = Extract(password, withLog: false, out data, out _);
                Array.Resize(ref log, logLength);
                File.WriteAllBytes(file.Filename, data);
                File.WriteAllBytes(FileHelper.GetLogFile(file.Filename), log);
            }
            using var reading = new LiteDatabase(Connection(file.Filename, password, Mode.DefaultShared, readOnly: true));
            using var writing = new LiteDatabase(Connection(file.Filename, password, Mode.DefaultShared, readOnly: false));
            using (var other = new MvccProcess("legacy-readonly-attach", file.Filename, password))
            {
                await other.Expect("ready");
                foreach (var abandon in new[] { false, true, false })
                {
                    // The writable connection reads the file as it is through the read of the read-only one.
                    reading.GetCollection("rows").Count().Should().Be(Rows);
                    using var rows = writing.GetCollection("rows").FindAll().GetEnumerator();
                    rows.MoveNext().Should().BeTrue();
                    if (!abandon) Finish(rows).Should().Equal(Enumerable.Range(1, Rows));
                }
                Read(file.Filename).Should().Equal(data, "nothing was converted next to the other process");
                Read(FileHelper.GetLogFile(file.Filename)).Should().Equal(log);
                await other.Finish(release: true);
            }
            writing.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 });
            reading.GetCollection("rows").Count().Should().Be(Rows);
            reading.GetCollection("other").Count().Should().Be(1);
        }
#endif
    }
}
