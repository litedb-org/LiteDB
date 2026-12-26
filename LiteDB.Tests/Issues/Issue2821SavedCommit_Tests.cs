using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// The automatic checkpoint runs inside the write call, after its commit is saved. When it failed, for
    /// example on a full disk, the call threw although the commit was there after a reopen, and a retry
    /// saved it twice (#2821). A saved commit now reports success and the failure shows on the next call and
    /// as a diagnostic event; a commit that may be lost is still reported as failed.
    /// </summary>
    [Trait("Category", "IoSafety")]
    [Collection(NativeFileSyncCollection.Name)]
    public class Issue2821SavedCommit_Tests
    {
        private const int EIO = 5;
        private const int ENOSPC = 28;
        private const string Failure = "injected checkpoint failure";

        public static IEnumerable<object[]> DirectFailures()
        {
            foreach (var password in new[] { null, "secret" })
            foreach (var durable in new[] { true, false })
            foreach (var failure in new[] { "data-write", "data-write-denied", "data-sync", "before-log", "reclaim" })
                yield return new object[] { password, durable, failure };
            yield return new object[] { null, true, "log-sync" };
            yield return new object[] { "secret", true, "log-sync" };
            // The sync after the checkpoint wrote its journal behind the commits. That one was the first of the log.
            yield return new object[] { null, true, "journal-sync" };
            yield return new object[] { "secret", true, "journal-sync" };
        }

        [Theory]
        [MemberData(nameof(DirectFailures))]
        public void Direct_insert_succeeds_and_the_next_call_reports_the_failed_checkpoint(string password, bool durable, string failure)
        {
            using var file = new SeededFile(password);
            file.Seed();
            using var events = new CheckpointEvents(file.Filename);
            var settings = file.Settings(durable);
            if (failure == "journal-sync") settings.CheckpointSyncs = 4; // fewer sync the log once
            using (var engine = new LiteEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var rows = db.GetCollection("rows");
                using (var fault = new Fault(engine, file, failure))
                {
                    rows.Insert(Row(1));

                    fault.Hits.Should().Be(1, "the checkpoint after the insert met the failure, and nothing was retried on the failed handle");
                    events.Messages.Should().ContainSingle("the failure is visible although the call succeeded");
                    new FileInfo(file.Log).Length.Should().BeGreaterThan(0, "the log keeps the commit until a checkpoint succeeds");
                    var data = TempFile.ReadAllBytesShared(file.Filename);
                    var log = TempFile.ReadAllBytesShared(file.Log);

                    // The engine is stopped: nothing may build on it, and the caller learns why.
                    Action write = () => rows.Insert(Row(2));
                    write.Should().Throw<Exception>().WithMessage("Engine closed after*" + fault.Message + "*")
                        .Which.Should().BeOfType(failure == "data-write-denied" ? typeof(LiteException) : typeof(IOException));
                    Action read = () => rows.FindById(1);
                    read.Should().Throw<Exception>().WithMessage("Engine closed after*");
                    Action checkpoint = () => engine.Checkpoint();
                    checkpoint.Should().Throw<Exception>("an explicit checkpoint never hides a failure");
                    engine.Dispose();

                    fault.Hits.Should().Be(1, "no write or sync goes through the handles of a stopped engine");
                    TempFile.ReadAllBytesShared(file.Filename).Should().Equal(data);
                    TempFile.ReadAllBytesShared(file.Log).Should().Equal(log);
                }
            }
            file.VerifyRows(1);
        }

        /// <summary>The same three ways to commit, on every connection type: none reports a saved commit as failed.</summary>
        [Theory]
        [InlineData(ConnectionType.Direct, null, "auto")]
        [InlineData(ConnectionType.Shared, null, "auto", false)]
        [InlineData(ConnectionType.Shared, "secret", "explicit", false)]
        [InlineData(ConnectionType.Shared, null, "handle", false)]
        [InlineData(ConnectionType.Shared, null, "auto", true, false)]
        [InlineData(ConnectionType.Shared, "secret", "explicit", true, false)]
        [InlineData(ConnectionType.Shared, null, "handle", true, false)]
        [InlineData(ConnectionType.Shared, null, "auto", false, false)]
        [InlineData(ConnectionType.Direct, null, "explicit")]
        [InlineData(ConnectionType.Direct, "secret", "explicit")]
        [InlineData(ConnectionType.Direct, null, "handle")]
        [InlineData(ConnectionType.Shared, null, "auto")]
        [InlineData(ConnectionType.Shared, "secret", "auto")]
        [InlineData(ConnectionType.Shared, null, "explicit")]
        [InlineData(ConnectionType.Shared, "secret", "explicit")]
        [InlineData(ConnectionType.Shared, null, "handle")]
        public void Every_kind_of_commit_is_reported_as_saved(ConnectionType connection, string password, string kind,
            bool durable = true, bool oneFile = true)
        {
            using var file = new SeededFile(password);
            file.Seed();
            using var events = new CheckpointEvents(file.Filename);
            using (var db = file.Open(connection, durable, oneFile))
            {
                var (saved, hits) = (false, 0);
                // Opening an encrypted file syncs it: only the checkpoint's sync, after the commit's, fails.
                using (new SyncErrno(path =>
                {
                    if (path == file.Log) saved = true;
                    if (!saved || path != file.Filename) return 0;
                    hits++;
                    return EIO;
                }))
                {
                    if (kind == "auto") db.GetCollection("rows").Insert(Row(1));
                    else if (kind == "explicit")
                    {
                        db.BeginTrans().Should().BeTrue();
                        db.GetCollection("rows").Insert(Row(1));
                        db.Commit().Should().BeTrue();
                    }
                    else
                    {
                        using var transaction = db.BeginTransaction();
                        transaction.GetCollection("rows").Insert(Row(1));
                        transaction.Commit();
                        transaction.State.Should().Be(LiteTransactionState.Committed);
                    }
                    hits.Should().BeGreaterThan(0, "the checkpoint reached the sync that fails");
                    events.Messages.Should().NotBeEmpty().And.OnlyContain(message => message.StartsWith("Device sync of"),
                        "the event tells the cause, not what a stopped engine advises");
                }

                if (connection == ConnectionType.Shared)
                {
                    // A Shared call starts from the log again: the connection recovers by itself.
                    db.Commit().Should().BeFalse("no transaction is left, and none is reported as lost");
                    db.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(0, 1);
                    db.GetCollection("rows").Insert(Row(2));
                }
                else
                {
                    Action next = () => db.GetCollection("rows").Insert(Row(2));
                    next.Should().Throw<Exception>().WithMessage("Engine closed after an I/O failure*");
                }
            }
            if (connection == ConnectionType.Shared) file.VerifyRows(1, 2);
            else file.VerifyRows(1);
        }

        /// <summary>
        /// The report of the issue: the disk is full. Every insert that was reported as saved is there after a
        /// reopen, and none that was reported as failed.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Full_disk_answers_match_what_a_reopen_finds(bool dataFull)
        {
            using var data = new LimitedStream(dataFull ? 12 * 8192 : long.MaxValue);
            using var log = new LimitedStream(dataFull ? long.MaxValue : 40 * 8192);
            var saved = new List<int>();
            Exception failure = null;
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = data, LogStream = log })))
            {
                db.CheckpointSize = dataFull ? 5 : 1000;
                var rows = db.GetCollection("rows");
                for (var id = 1; id <= 200 && failure == null; id++)
                {
                    try { rows.Insert(Row(id)); saved.Add(id); }
                    catch (IOException error) { failure = error; }
                }
            }
            failure.Should().NotBeNull("the disk is full in the end");
            (data.Refused + log.Refused).Should().BeGreaterThan(0);

            using var recovered = new LiteDatabase(new LiteEngine(new EngineSettings
            {
                DataStream = new MemoryStream(data.ToArray()), LogStream = new MemoryStream(log.ToArray())
            }));
            var found = recovered.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).ToArray();
            found.Should().Equal(saved, "a retry of a failed insert must not find it saved, and a saved one must be there");
        }

        /// <summary>Without a synced commit, a failed sync of the log can lose it: the call must not claim success.</summary>
        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void Commit_without_its_own_sync_fails_when_the_checkpoint_cannot_sync_the_log(string password)
        {
            using var file = new SeededFile(password);
            file.Seed();
            using var engine = new LiteEngine(file.Settings(durable: false));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            using var fault = new Fault(engine, file, "log-sync");
            Action insert = () => db.GetCollection("rows").Insert(Row(1));
            insert.Should().Throw<IOException>().WithMessage("*" + fault.Message + "*");
            fault.Hits.Should().Be(1);
        }

        /// <summary>
        /// The checkpoint pads the log. A device sync must find that written already: on a full disk it is this write
        /// that fails, and as a part of the sync it would count as a failed one, which can lose a commit.
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void Nothing_is_left_to_write_when_a_sync_of_the_log_begins(string password)
        {
            using var file = new SeededFile(password);
            file.Seed();
            using var engine = new LiteEngine(file.Settings(durable: false));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var (before, during) = (new List<string>(), new List<string>());
            engine.SimulateCrashPoint = point =>
            {
                if (point == "log-after-buffer-flush") before.Add(Convert.ToBase64String(TempFile.ReadAllBytesShared(file.Log)));
            };
            // Consulted after the stream wrote its buffer.
            using var sync = new SyncErrno(path =>
            {
                if (path == file.Log && before.Count > during.Count) during.Add(Convert.ToBase64String(TempFile.ReadAllBytesShared(file.Log)));
                return 0;
            });
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            before.Should().NotBeEmpty();
            during.SequenceEqual(before).Should().BeTrue("the file has its content before each sync");
        }

        /// <summary>The same for a handle, whose state must not say that it committed.</summary>
        [Fact]
        public void Handle_whose_commit_may_be_lost_is_indeterminate()
        {
            using var file = new SeededFile(null);
            file.Seed();
            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, DurableCommits = false });
            using var transaction = db.BeginTransaction();
            transaction.GetCollection("rows").Insert(Row(1));
            using (new SyncErrno(path => path == file.Log ? EIO : 0))
            {
                Action commit = () => transaction.Commit();
                commit.Should().Throw<IOException>();
            }
            transaction.State.Should().Be(LiteTransactionState.Indeterminate);
        }

        /// <summary>A stream database without a log stream keeps its log in memory: it goes with the stopped engine.</summary>
        [Fact]
        public void Commit_in_a_log_that_goes_with_the_engine_is_reported_as_failed()
        {
            using var data = new LimitedStream(long.MaxValue);
            using var db = new LiteDatabase(data);
            db.CheckpointSize = 1;
            db.GetCollection("rows").Insert(Row(1));
            data.Limit = 0;
            Action insert = () => db.GetCollection("rows").Insert(Row(2));
            insert.Should().Throw<IOException>();

            using var recovered = new LiteDatabase(new MemoryStream(data.ToArray()));
            recovered.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1);
        }

        /// <summary>The same until its last sync of the data file: no journal would repair a torn header.</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public void Commit_in_a_log_that_goes_with_the_engine_needs_the_whole_checkpoint(int failing)
        {
            using var file = new SeededFile(null);
            using var data = new FileStream(file.Filename, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite);
            // With fewer syncs the header is published by the first.
            using var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = data, CheckpointSyncs = 4 }));
            db.CheckpointSize = 1;
            db.GetCollection("rows").Insert(Row(1));
            var syncs = 0;
            using (new SyncErrno(path => ++syncs == failing ? EIO : 0))
            {
                var insert = Record.Exception(() => db.GetCollection("rows").Insert(Row(2)));
                syncs.Should().BeGreaterThanOrEqualTo(failing);
                insert.Should().BeAssignableTo<IOException>();
            }
        }

        /// <summary>The checkpoint finds the log damaged: the commit may not survive a reopen, and damage is never hidden.</summary>
        [Fact]
        public void Commit_fails_when_the_checkpoint_finds_a_damaged_log()
        {
            using var log = new MemoryStream();
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = log });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 1;
            engine.CheckpointStage = stage =>
            {
                if (stage == "before-commit-lock") log.GetBuffer()[log.Length / 2] ^= 0xff;
            };
            Action insert = () => db.GetCollection("rows").Insert(Row(1));
            insert.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.CHECKSUM_MISMATCH);
        }

        /// <summary>Control: a commit whose own sync fails is never reported as saved.</summary>
        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void Commit_whose_own_sync_fails_is_reported_as_failed(ConnectionType connection)
        {
            using var file = new SeededFile(null);
            file.Seed();
            using var db = file.Open(connection);
            db.CheckpointSize = 0;
            using (new SyncErrno(path => path == file.Log ? EIO : 0))
            {
                Action insert = () => db.GetCollection("rows").Insert(Row(1));
                insert.Should().Throw<IOException>();
            }
        }

        internal static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["text"] = new string((char)('a' + id % 26), 6000) };

        internal sealed class SeededFile : IDisposable
        {
            private readonly TempFile _file = new TempFile();
            private readonly string _password;

            internal SeededFile(string password) => _password = password;

            internal string Filename => _file.Filename;

            internal string Log => FileHelper.GetLogFile(_file.Filename);

            /// <summary>One checkpointed row, and a pragma that makes the next insert checkpoint.</summary>
            internal void Seed()
            {
                using var db = this.Open(ConnectionType.Direct);
                db.GetCollection("rows").Insert(Row(0));
                db.CheckpointSize = 1;
            }

            internal EngineSettings Settings(bool durable) =>
                new EngineSettings { Filename = this.Filename, Password = _password, DurableCommits = durable };

            internal LiteDatabase Open(ConnectionType connection, bool durable = true, bool oneFile = true)
            {
                var settings = new ConnectionString
                {
                    Filename = this.Filename, Password = _password, Connection = connection, DurableCommits = durable
                };
                // One file is the default where it exists; asking for it is refused below .NET 8.
                if (!oneFile) settings.SharedOneFile = false;
                return new LiteDatabase(settings);
            }

            /// <summary>Each acknowledged row once and complete, after recovery and from the data file alone.</summary>
            internal void VerifyRows(params int[] inserted)
            {
                var expected = new[] { 0 }.Concat(inserted).Select(id => JsonSerializer.Serialize(Row(id))).ToArray();
                for (var pass = 0; pass < 2; pass++)
                {
                    using var db = this.Open(ConnectionType.Direct);
                    db.GetCollection("rows").Query().OrderBy("_id").ToArray().Select(x => JsonSerializer.Serialize(x)).Should().Equal(expected);
                    db.Checkpoint();
                }
                File.Exists(this.Log).Should().BeFalse("the later checkpoint retired the log");
            }

            public void Dispose()
            {
                if (File.Exists(this.Log)) File.Delete(this.Log);
                _file.Dispose();
            }
        }

        /// <summary>One failing step of the checkpoint. Counts how often the step was reached.</summary>
        private sealed class Fault : IDisposable
        {
            private readonly SyncErrno _sync;
            private bool _checkpointing;
            private int _passed;

            internal Fault(LiteEngine engine, SeededFile file, string failure)
            {
                switch (failure)
                {
                    case "data-write":
                    case "data-write-denied":
                        engine.SimulateDataWriteFail = page =>
                        {
                            Hits++;
                            throw failure == "data-write" ? new IOException(Failure) : new UnauthorizedAccessException(Failure);
                        };
                        break;
                    case "before-log":
                    case "reclaim":
                        engine.CheckpointStage = stage =>
                        {
                            if (stage != (failure == "reclaim" ? "before-reclaim" : "before-index-lock")) return;
                            Hits++;
                            throw new IOException(Failure, Issue2821FailedSync_Tests.CannotWrite("full").HResult);
                        };
                        break;
                    default:
                        this.Message = "Device sync of";
                        var target = failure == "data-sync" ? file.Filename : file.Log;
                        engine.CheckpointStage = stage => _checkpointing = true;
                        _sync = new SyncErrno(path =>
                        {
                            if (!_checkpointing || path != target || (failure == "journal-sync" && ++_passed == 1)) return 0;
                            Hits++;
                            return EIO;
                        });
                        break;
                }
            }

            internal int Hits { get; private set; }

            internal string Message { get; } = Failure;

            public void Dispose() => _sync?.Dispose();
        }

        internal static DiskService Disk(LiteEngine engine) => (DiskService)typeof(LiteEngine)
            .GetField("_disk", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(engine);

        internal sealed class SyncErrno : IDisposable
        {
            internal SyncErrno(Func<string, int> errno) => NativeFileSync.SimulateErrno = errno;

            public void Dispose() => NativeFileSync.SimulateErrno = null;
        }

        /// <summary>A file on a disk with room up to <see cref="Limit"/>.</summary>
        internal sealed class LimitedStream : MemoryStream
        {
            internal LimitedStream(long limit) => this.Limit = limit;

            internal long Limit { get; set; }

            internal int Refused { get; private set; }

            public override void Write(byte[] buffer, int offset, int count)
            {
                this.Require(this.Position + count);
                base.Write(buffer, offset, count);
            }

            public override void SetLength(long value)
            {
                this.Require(value);
                base.SetLength(value);
            }

            private void Require(long end)
            {
                if (end <= this.Limit) return;
                this.Refused++;
                throw new IOException("No space left on device", ENOSPC);
            }
        }

        internal sealed class CheckpointEvents : EventListener
        {
            private readonly string _filename;
            private readonly List<string> _messages = new List<string>();

            internal CheckpointEvents(string filename) => _filename = filename;

            internal string[] Messages { get { lock (_messages) return _messages.ToArray(); } }

            protected override void OnEventSourceCreated(EventSource source)
            {
                if (source.Name == "LiteDB.Shared") this.EnableEvents(source, EventLevel.Warning);
            }

            protected override void OnEventWritten(EventWrittenEventArgs e)
            {
                if (e.EventId == 6 && e.Payload?.FirstOrDefault() as string == _filename)
                    lock (_messages) _messages.Add((string)e.Payload[2]);
            }
        }
    }
}
