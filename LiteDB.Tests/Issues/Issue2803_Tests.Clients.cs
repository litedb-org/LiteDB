using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>What the layers above the engine do after a failed statement must not hide its error either.</summary>
    public partial class Issue2803_Tests
    {
        private static readonly byte[] Content = Enumerable.Range(0, 600000).Select(i => (byte)(i * 13)).ToArray();

        /// <summary>The Dispose of the using block does not write again: neither its own error nor a file with a missing chunk.</summary>
        [Theory]
        [InlineData(false, true, false)]
        [InlineData(false, false, false)]
        [InlineData(true, true, false)]
        [InlineData(true, false, false)]
        [InlineData(false, false, true)]
        [InlineData(true, false, true)]
        public void Failed_write_of_a_file_stream_is_what_the_using_block_throws(bool shared, bool rollbackFails, bool replaces)
        {
            using var file = new Database(null);
            file.Seed();
            var fault = new Fault(new IOException("injected rollback failure"));
            ILiteEngine engine = shared ? new SharedEngine(file.Settings()) : new LiteEngine(file.Settings());
            using (engine)
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                // The replaced file has as many chunks as arrive before the failure: they must not pass as its content.
                if (replaces) db.FileStorage.Upload("b", "old.bin", new MemoryStream(new byte[LiteFileStream<string>.MAX_CHUNK_SIZE]), new BsonDocument { ["k"] = 1 });
                BlockChunks(db, replaces ? 1 : 0);
                Exception written = null, again = null, flushed = null;
                // OpenWrite stores a record of its own, which must not fail.
                var armed = false;
                SharedOwnershipEvents.CoreStage = (connection, opened, stage) =>
                {
                    if (armed && fault.Hits == 0 && ReferenceEquals(connection, engine) && stage == SharedOwnershipEvents.Opened)
                        opened.SimulateDiskWriteFail = fault.Hit;
                };
                Exception failure;
                try
                {
                    failure = Record.Exception(() =>
                    {
                        using var stream = db.FileStorage.OpenWrite("b", "b.bin");
                        armed = rollbackFails;
                        if (armed && Core(engine) != null) Core(engine).SimulateDiskWriteFail = fault.Hit;
                        written = Record.Exception(() => stream.Write(Content, 0, Content.Length));
                        again = Record.Exception(() => stream.Write(Content, 0, 10));
                        flushed = Record.Exception(() => stream.Flush());
                        // The content of a replaced file gets its numbers when it is complete.
                        if (replaces) (written, again) = (flushed, Record.Exception(() => stream.Write(Content, 0, 10)));
                        if (written != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(written).Throw();
                    });
                }
                finally { SharedOwnershipEvents.CoreStage = null; }

                failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
                failure.Should().BeSameAs(written);
                fault.Hits.Should().Be(rollbackFails ? 1 : 0);
                if (rollbackFails) Attached(failure, fault.Error);
                foreach (var later in new[] { again, flushed }) later.Should().BeSameAs(written);
            }
            using (var db = new LiteDatabase(new LiteEngine(file.Settings())))
            {
                db.FileStorage.Exists("b").Should().Be(replaces);
                if (replaces)
                {
                    db.FileStorage.FindById("b").Filename.Should().Be("old.bin", "the new name comes with the new content");
                    using (var old = new MemoryStream())
                    {
                        db.FileStorage.Download("b", old);
                        old.ToArray().Should().Equal(new byte[LiteFileStream<string>.MAX_CHUNK_SIZE]);
                    }
                    // The documented way on, without naming the metadata again.
                    db.GetCollection("_chunks").DropIndex("n");
                    using (var stream = db.FileStorage.OpenWrite("b", "new.bin")) stream.Write(Content, 0, Content.Length);
                    using var download = new MemoryStream();
                    db.FileStorage.Download("b", download).Metadata["k"].AsInt32.Should().Be(1);
                    download.ToArray().Should().Equal(Content);
                }
                db.FileStorage.Delete("b").Should().Be(replaces);
                if (replaces) db.GetCollection("_chunks").Count("$._id.f = 'b'").Should().Be(0);
                db.FileStorage.Exists("a").Should().BeTrue();
            }
            file.Verify();
        }

        /// <summary>Opening a file for writing fails before anything of it changed: it is still there.</summary>
        [Fact]
        public void Failed_open_of_a_file_stream_keeps_the_old_file()
        {
            using var file = new Database(null);
            file.Seed();
            using var db = new LiteDatabase(new LiteEngine(file.Settings()));
            db.FileStorage.Upload("b", "b.bin", new MemoryStream(Content), new BsonDocument { ["k"] = 1 });
            db.Timeout = TimeSpan.FromSeconds(1);
            using var locked = new ManualResetEventSlim();
            using var done = new ManualResetEventSlim();
            var holder = Task.Factory.StartNew(() =>
            {
                db.BeginTrans();
                db.GetCollection("_chunks").Insert(new BsonDocument { ["_id"] = 1 });
                locked.Set();
                done.Wait(Bound);
                db.Rollback();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                locked.Wait(Bound).Should().BeTrue();
                Record.Exception(() => db.FileStorage.OpenWrite("b", "new.bin")).Should().BeOfType<LiteException>()
                    .Which.ErrorCode.Should().Be(LiteException.LOCK_TIMEOUT);
            }
            finally { done.Set(); }
            holder.Wait(Bound).Should().BeTrue();

            using var download = new MemoryStream();
            db.FileStorage.Download("b", download).Metadata["k"].AsInt32.Should().Be(1);
            download.ToArray().Should().Equal(Content);
        }

        /// <summary>A third failure, while the Shared connection gives the database back, hides neither of the first two.</summary>
        [Theory]
        [SharedLayouts("auto", "insert")]
        [SharedLayouts("explicit", "insert")]
        [SharedLayouts("handle", "insert")]
        public void Failed_release_of_a_shared_connection_does_not_hide_why_the_statement_failed(string owner, string statement, bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            var fault = new Fault(new IOException("injected rollback failure"));
            var release = new IOException("injected close failure");
            using (var engine = new SharedEngine(Sharing(file, oneFile)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var closes = 0;
                engine.OwnershipStage = stage =>
                {
                    if (stage == "core-closed" && fault.Hits == 1 && closes++ == 0) throw release;
                };

                var failure = Fail(db, engine, owner, statement, fault, null);

                closes.Should().BeGreaterThan(0);
                failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
                Attached(failure, fault.Error);
                Attached(failure, release, "LiteDB.SharedRelease");
                if (owner == "explicit") Record.Exception(() => db.Commit()).InnerException.Should().BeSameAs(fault.Error);
                Exception peerFailure = null;
                OnAnotherThread(() => peerFailure = Record.Exception(() => InsertWithPeer(file, Sharing(file, oneFile))));
                peerFailure.Should().BeNull("the connection gave everything back");
                db.GetCollection("rows").Insert(Row(21));
            }
            file.Verify(20, 21);
        }

        [Theory]
        [InlineData("query", false)]
        [InlineData("pragma", false)]
        [SharedLayouts("rollback")]
        [SharedLayouts("commit")]
        public void Failed_release_after_another_failed_shared_call_is_attached(string call, bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            var release = new IOException("injected close failure");
            var first = new Fault(new IOException("injected failure of the call"));
            using (var engine = new SharedEngine(Sharing(file, oneFile)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                Exception failure;
                var closes = 0;
                void FailRelease() => engine.OwnershipStage = stage => { if (stage == "core-closed" && closes++ == 0) throw release; };
                if (call == "query" || call == "pragma")
                {
                    FailRelease();
                    failure = Record.Exception(() => 
                        call == "pragma" ? db.Pragma("NO_SUCH_PRAGMA") : (object)db.Execute("SELECT $ INTO copy FROM $no_such_collection"));
                    failure.Should().BeOfType<LiteException>();
                }
                else
                {
                    db.BeginTrans().Should().BeTrue();
                    db.GetCollection("rows").Insert(Row(10, 20000));
                    Core(engine).SimulateDiskWriteFail = first.Hit;
                    FailRelease();
                    failure = Record.Exception(() => { if (call == "commit") db.Commit(); else db.Rollback(); });
                    first.Hits.Should().Be(1);
                    failure.Should().BeSameAs(first.Error);
                }
                closes.Should().BeGreaterThan(0);
                Attached(failure, release, "LiteDB.SharedRelease");
                db.GetCollection("rows").Insert(Row(21));
            }
            file.Verify(21);
        }

        /// <summary>The database is closed while the upload's failed write rolls back: the caller sees a closed database, once.</summary>
        [Fact]
        public void Upload_cut_off_by_dispose_reports_a_closed_database()
        {
            using var file = new Database(null);
            file.Seed();
            using (var engine = new LiteEngine(file.Settings()))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                BlockChunks(db);
                Task closing = null;
                using var begun = new ManualResetEventSlim();
                ((EngineState)Field(engine, "_state")).CloseBegun = begun.Set;
                var fault = new Fault(new IOException("injected rollback failure"))
                {
                    Before = () =>
                    {
                        closing = Task.Factory.StartNew(engine.Dispose, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        begun.Wait(Bound);
                    }
                };
                engine.SimulateDiskWriteFail = fault.Hit;

                var failure = Record.Exception(() => db.FileStorage.Upload("b", "b.bin", new MemoryStream(Content)));

                closing.Wait(Bound).Should().BeTrue();
                fault.Hits.Should().Be(1);
                failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
                failure.InnerException.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
                failure.InnerException.Data[RollbackKey].ToString().Should().Contain("injected rollback failure");
            }
            file.Verify();
        }

        /// <summary>A failed disk write stops the engine itself, so the upload's rollback has nothing new to tell.</summary>
        [Fact]
        public void Upload_reports_a_failed_disk_write_itself()
        {
            using var file = new Database(null);
            file.Seed();
            var fault = new Fault(new IOException("injected write failure"));
            using (var engine = new LiteEngine(SmallTransactions(file)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.FileStorage.Upload("a", "a.bin", new MemoryStream(new byte[10]));
                engine.SimulateDiskWriteFail = fault.Hit;
                Record.Exception(() => db.FileStorage.Upload("b", "b.bin", new MemoryStream(Content))).Should().BeSameAs(fault.Error);
            }
            file.Verify();
        }

        /// <summary>Of a handle that ends after a failure, the reader, the rollback and the call can fail: the call's error is thrown.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Handle_reports_every_failure_of_its_end(bool commit)
        {
            using var file = new Database(null);
            file.Seed();
            using (var engine = new LiteEngine(file.Settings()))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            using (var transaction = db.BeginTransaction())
            {
                var handle = (LiteTransaction)transaction;
                transaction.GetCollection("rows").Insert(Row(9, 20000));
                var fault = new Fault(new IOException("injected rollback failure"));
                var reading = new InvalidDataException("injected reader failure");
                if (commit)
                {
                    // A cursor that the handle does not know: the engine refuses the commit and keeps the transaction.
                    Context(transaction).Transaction.AddCursor(new CursorInfo("rows", new Query()));
                    engine.SimulateDiskWriteFail = fault.Hit;

                    var refused = Record.Exception(() => transaction.Commit());

                    refused.Should().BeOfType<LiteException>().Which.Message.Should().Contain("open cursors");
                    Attached(refused, fault.Error, "LiteDB.TransactionCleanupError");
                }
                else
                {
                    ((HandleReaders)Field(handle, "_readers")).Add(new TransactionReader(handle, new FailingReader(reading)));
                    engine.SimulateDiskWriteFail = fault.Hit;
                    var first = new FormatException("the caller's code failed");

                    Record.Exception(() => handle.Run<int>(() => throw first)).Should().BeSameAs(first);

                    var readers = first.Data["LiteDB.TransactionCleanupError"].Should().BeOfType<AggregateException>().Which;
                    readers.InnerException.Should().BeSameAs(reading);
                    Attached(readers, fault.Error, "LiteDB.TransactionRollback");
                }
                fault.Hits.Should().Be(1);
                transaction.State.Should().Be(LiteTransactionState.Failed);
            }
            file.Verify();
        }

        private sealed class FailingReader : IBsonDataReader
        {
            private readonly Exception _error;
            internal FailingReader(Exception error) => _error = error;
            public BsonValue this[string field] => null;
            public string Collection => "rows";
            public BsonValue Current => null;
            public bool HasValues => false;
            public bool Read() => false;
            public void Dispose() => throw _error;
        }

        private static EngineSettings Sharing(Database file, bool oneFile)
        {
            var settings = file.Settings();
            settings.SharedOneFile = oneFile;
            return settings;
        }

        /// <summary>This chunk of every further file breaks a unique index.</summary>
        private static void BlockChunks(LiteDatabase db, int number = 0)
        {
            db.FileStorage.Upload("a", "a.bin", new MemoryStream(new byte[LiteFileStream<string>.MAX_CHUNK_SIZE * number + 10]));
            db.GetCollection("_chunks").EnsureIndex("n", "IIF($._id.n = " + number + ", 0, $._id)", unique: true);
        }
    }
}
