#if DEBUG || TESTING
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Internals;
using Xunit;
using static LiteDB.Tests.Issues.Issue2821SavedCommit_Tests;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Database files whose device sync fails: which commits are reported as saved, and which part of the log the
    /// engine writes again, so that the next successful sync covers it (see UnsyncedLogRewrite_Tests).
    /// </summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class Issue2821FailedSync_Tests
    {
        private const int EIO = 5;

        /// <summary>The frames, and the start of the rest, that were completely written again.</summary>
        private sealed class Rewritten
        {
            internal readonly HashSet<long> Frames = new HashSet<long>();
            internal long Rest = long.MaxValue;

            internal Rewritten(LiteEngine engine) => Disk(engine).LogRewritten = (position, all) =>
            {
                if (all) Rest = Math.Min(Rest, position);
                else Frames.Add(position);
            };
        }

        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void Only_what_no_earlier_commit_synced_is_written_again(string password)
        {
            using var file = new SeededFile(password);
            using var engine = new LiteEngine(file.Settings(durable: true));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(Row(1));
            var end = Disk(engine).GetFileLength(FileOrigin.Log);
            var rewritten = new Rewritten(engine);
            using (new SyncErrno(path => path == file.Log ? EIO : 0))
            {
                Action insert = () => db.GetCollection("rows").Insert(Row(2));
                insert.Should().Throw<IOException>();
            }
            rewritten.Rest.Should().Be(end);
        }

        /// <summary>Slots inside the confirmed part of the log, cleared by a checkpoint or used again by a commit.</summary>
        [Theory]
        [InlineData(null, true)]
        [InlineData("secret", true)]
        [InlineData(null, false)]
        [InlineData("secret", false)]
        public void Slots_written_since_the_last_sync_are_written_again(string password, bool reuse)
        {
            using var file = new SeededFile(password);
            using var engine = new LiteEngine(file.Settings(durable: true));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            for (var pass = 0; pass < 10; pass++) db.GetCollection("rows").Upsert(Enumerable.Range(0, 20).Select(Row));
            using var reader = engine.Query("rows", new Query());
            var failing = false;
            int cleared = 0;
            var written = new HashSet<long>();
            var rewritten = new Rewritten(engine);
            using (new SyncErrno(path => failing && path == file.Log ? EIO : 0))
            {
                if (reuse)
                {
                    engine.Checkpoint();
                    var end = Disk(engine).GetFileLength(FileOrigin.Log);
                    engine.SimulateDiskWriteFail = page => { if (page.Position < end) written.Add(page.Position); };
                    failing = true;
                    Exception other = null;
                    var thread = new Thread(() =>
                        other = Record.Exception(() => db.GetCollection("other").Insert(Enumerable.Range(0, 20).Select(Row))));
                    thread.Start();
                    thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
                    other.Should().BeAssignableTo<IOException>();
                    written.Should().NotBeEmpty("the commit used slots again");
                    rewritten.Frames.Should().Contain(written);
                }
                else
                {
                    engine.CheckpointStage = stage => { if (stage == "wal-slot-cleared") { cleared++; failing = true; } };
                    Action checkpoint = () => engine.Checkpoint();
                    checkpoint.Should().Throw<IOException>();
                    cleared.Should().BeGreaterThan(0);
                    rewritten.Frames.Should().HaveCount(cleared);
                }
            }
        }

        /// <summary>
        /// Opening a reader of an encrypted log syncs it, on a thread that does not own the log's writer: what that
        /// sync lost is written again when the engine closes.
        /// </summary>
        [Fact]
        public void Failed_sync_of_a_new_reader_is_made_up_for_at_the_close()
        {
            using var file = new SeededFile("secret");
            file.Seed();
            var fromReader = false;
            using (var engine = new LiteEngine(file.Settings(durable: false)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(Row(1));
                var rewritten = new Rewritten(engine);
                using (new SyncErrno(path =>
                {
                    if (path != file.Log) return 0;
                    fromReader |= Environment.StackTrace.Contains("AesStream..ctor");
                    return EIO;
                }))
                {
                    Action checkpoint = () => engine.Checkpoint();
                    checkpoint.Should().Throw<IOException>();
                }
                engine.Dispose();
                fromReader.Should().BeTrue("otherwise this test proves nothing");
                rewritten.Rest.Should().Be(0);
            }
            file.VerifyRows(1);
        }

        /// <summary>
        /// Until the first checkpoint nothing but the header is in the data file, and nothing else can restore it. An
        /// engine that did not create the file syncs it with its first sync of the log. When that fails, the commit is
        /// as much in doubt as after a failed sync of the log.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Commit_is_in_doubt_when_the_header_of_a_new_database_cannot_be_synced(bool durable)
        {
            using var file = new SeededFile(null);
            using (var db = file.Open(ConnectionType.Direct)) db.CheckpointSize = 1;
            using var engine = new LiteEngine(file.Settings(durable));
            using var other = new LiteDatabase(engine, disposeOnClose: false);
            var hits = 0;
            using (new SyncErrno(path => path == file.Filename && ++hits > 0 ? EIO : 0))
            {
                Action insert = () => other.GetCollection("rows").Insert(Row(1));
                insert.Should().Throw<IOException>();
                hits.Should().Be(1);
                Action next = () => other.GetCollection("rows").Count();
                next.Should().Throw<IOException>().WithMessage("Engine closed after an I/O failure*");
                var state = (EngineState)typeof(LiteEngine).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
                // The failed checkpoint after an opted-out commit stops the engine without a record.
                if (durable) state.WriteFailure.ToString().Should().Contain("data file");
            }
        }
    }
}
#endif
