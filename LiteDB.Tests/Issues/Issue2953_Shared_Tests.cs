using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// A Shared connection reads on a read-only snapshot, which cannot mark a damaged file. The connection repeats the
    /// failed read with a writable engine.
    /// </summary>
    public class Issue2953_Shared_Tests
    {
        private const int Count = 2000;
        private const int Damaged = 1900;

        [Theory]
        [InlineData(0)]
        [InlineData(3)]
        public void Damage_is_marked_although_a_later_read_uses_the_same_snapshot(int warmUps)
        {
            using var file = new TempFile();
            Save(file.Filename);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Shared))
            {
                var others = db.GetCollection("others");
                for (var i = 0; i < warmUps; i++) others.FindById(1)["_id"].AsInt32.Should().Be(1);

                Issue2953_Tests.AssertDamage(Record.Exception(() =>
                {
                    foreach (var row in db.GetCollection("rows").FindAll()) others.FindById(1)["_id"].AsInt32.Should().Be(1);
                }));
            }

            AssertMarked(file.Filename);
        }

        [Fact]
        public void Damage_is_marked_after_the_same_query_became_a_write()
        {
            using var file = new TempFile();
            Save(file.Filename);
            var before = 0;

            using (var engine = new SharedEngine(new EngineSettings { Filename = file.Filename }))
            {
                var query = new Query();
                using (var reader = engine.Query("rows", query))
                {
                    query.Into = "copy";
                    query.IntoAutoId = BsonAutoId.Int32;
                    query.Limit = 10;
                    Issue2953_Tests.AssertDamage(Record.Exception(() => { while (reader.Read()) before++; }));
                }
            }

            before.Should().BeGreaterThan(0);
            AssertMarked(file.Filename);
            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Shared, autoRebuild: true);
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            rebuilt.GetCollection("rows").Count().Should().Be(Count - 1);
            rebuilt.CollectionExists("copy").Should().BeFalse("the repeated read must not write");
        }

        [Fact]
        public void Damage_is_marked_with_a_read_transformation()
        {
            using var file = new TempFile();
            Save(file.Filename);
            var calls = 0;
            var settings = new EngineSettings { Filename = file.Filename, ReadTransform = (_, value) => { calls++; return value; } };

            using (var engine = new SharedEngine(settings))
            {
                Issue2953_Tests.AssertDamage(Record.Exception(() =>
                {
                    using var reader = engine.Query("rows", new Query());
                    while (reader.Read()) { }
                }));
                calls = 0;
            }

            calls.Should().Be(0, "nobody asked for the repeated read");
            AssertMarked(file.Filename);
        }

        [Fact]
        public void A_later_read_that_fails_otherwise_does_not_hide_the_damage()
        {
            using var file = new TempFile();
            Save(file.Filename);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Shared))
            {
                for (var i = 0; i < 3; i++) db.GetCollection("others").FindById(1)["_id"].AsInt32.Should().Be(1);
                using var failing = db.Execute("SELECT { x: 5 % (1500 - _id), p } FROM rows");
                failing.Read().Should().BeTrue();
                Issue2953_Tests.AssertDamage(Record.Exception(() => db.GetCollection("rows").FindAll().Count()));
                Record.Exception(() => failing.Dispose());
            }

            AssertMarked(file.Filename);
        }

        [Fact]
        public void Dispose_does_not_create_a_file_when_the_damaged_one_was_moved()
        {
            using var file = new TempFile();
            using var aside = new TempFile();
            Save(file.Filename);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Shared))
            {
                Issue2953_Tests.AssertDamage(Record.Exception(() => db.GetCollection("rows").FindAll().Count()));
                File.Delete(aside.Filename);
                WindowsFileRelease.Retry(() => File.Move(file.Filename, aside.Filename));
            }

            File.Exists(file.Filename).Should().BeFalse();
        }

        [Fact]
        public void A_query_that_writes_a_file_is_not_repeated()
        {
            using var file = new TempFile();
            Save(file.Filename);
            var output = Path.Combine(Path.GetTempPath(), "issue2953-" + Guid.NewGuid().ToString("N") + ".json");

            try
            {
                using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Shared))
                {
                    var target = output.Replace('\\', '/');
                    var error = Record.Exception(() => db.Execute($"SELECT $ FROM $query(\"SELECT $ INTO $file({{ filename: '{target}', overwritten: true }}) FROM rows\")").ToArray());
                    Issue2953_Tests.AssertDamage(error);
                    File.WriteAllText(output, "mine");
                }

                File.ReadAllText(output).Should().Be("mine");
            }
            finally
            {
                File.Delete(output);
            }
        }

        [Fact]
        public void Dispose_waits_for_another_connection_to_mark_the_file()
        {
            using var file = new TempFile();
            Save(file.Filename);
            using var peer = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Shared);
            using var held = new ManualResetEventSlim();
            var transaction = new Thread(() =>
            {
                peer.BeginTrans();
                peer.GetCollection("others").Update(new BsonDocument { ["_id"] = 1, ["v"] = 1 });
                held.Set();
                Thread.Sleep(200);
                peer.Rollback();
            });

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Shared))
            {
                Issue2953_Tests.AssertDamage(Record.Exception(() => db.GetCollection("rows").FindAll().Count()));
                transaction.Start();
                held.Wait(TimeSpan.FromMinutes(1)).Should().BeTrue();
            }

            AssertMarked(file.Filename);
            transaction.Join();
        }

        /// <summary>One-file Shared rebuilds only while one connection uses the file: until then both go on with it as it is.</summary>
        [Theory]
        [InlineData(false)]
#if NET8_0_OR_GREATER
        [InlineData(true)]
#endif
        public void Other_connections_see_every_checkpoint_after_one_marked_the_file(bool oneFile)
        {
#if NET8_0_OR_GREATER
            if (oneFile && !LiteDB.Client.Shared.SharedMemoryAuthority.IsPlatformQualified) return;
#endif
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            Save(file.Filename);
            LiteDatabase open() => new LiteDatabase(new ConnectionString
            {
                Filename = file.Filename, Connection = ConnectionType.Shared, AutoRebuild = true, Collation = Collation.Default, SharedOneFile = oneFile
            });
            using var first = open();
            using var second = open();
            for (var i = 0; i < 4; i++)
            {
                first.GetCollection("others").Count().Should().Be(1);
                second.GetCollection("others").Count().Should().Be(1);
            }

            Issue2953_Tests.AssertDamage(Record.Exception(() => first.GetCollection("rows").FindAll().Count()));
            first.GetCollection("others").Count().Should().Be(1);
            if (oneFile) AssertMarked(file.Filename);
            else File.Exists(backup.Name).Should().BeTrue("the next read marks and rebuilds the file");
            second.GetCollection("others").Upsert(new BsonDocument { ["_id"] = 1, ["v"] = 1 });
            first.GetCollection("big").Insert(Enumerable.Range(1, 40).Select(x => new BsonDocument { ["_id"] = x, ["p"] = new string('x', 6000) }));
            for (var i = 0; i < 4; i++) second.GetCollection("others").FindAll().Count().Should().Be(1);
            first.Checkpoint();

            second.GetCollection("big").FindAll().Count().Should().Be(40);
            if (!oneFile) return;

            AssertMarked(file.Filename);
            first.Dispose();
            second.Dispose();
            using var alone = open();
            alone.GetCollection("big").FindAll().Count().Should().Be(40);
            alone.GetCollection("rows").FindAll().Count().Should().Be(Count - 1);
            File.Exists(backup.Name).Should().BeTrue("the next connection has the file alone");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Damage_that_a_read_transformation_finds_in_another_database_does_not_mark_this_one(bool shared)
        {
            using var damaged = new TempFile();
            Save(damaged.Filename);
            using var file = new TempFile();
            using (var engine = new LiteEngine(file.Filename)) engine.Insert("a", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            using var other = Issue2953_Tests.Open(damaged.Filename, null, ConnectionType.Direct, readOnly: true);
            var settings = new EngineSettings
            {
                Filename = file.Filename,
                ReadTransform = (_, value) => { other.GetCollection("rows").FindAll().Count(); return value; }
            };

            using (var engine = shared ? (ILiteEngine)new SharedEngine(settings) : new LiteEngine(settings))
            {
                Issue2953_Tests.AssertDamage(Record.Exception(() =>
                {
                    using var reader = engine.Query("a", new Query());
                    while (reader.Read()) { }
                }));
            }

            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0);
        }

        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void Every_thread_gets_the_same_error_when_one_of_them_finds_damage(ConnectionType connection)
        {
            using var file = new TempFile();
            Save(file.Filename);
            var bytes = File.ReadAllBytes(file.Filename);
            var errors = new ConcurrentBag<Exception>();
#if DEBUG || TESTING
            // Closing the engine under a reader can leave a page in use, which only these builds check
            var inUse = PageBuffer.FinalizedInUse;
            PageBuffer.FinalizedInUse = _ => { };
            try
            {
#endif
                for (var round = 0; round < 10; round++)
                {
                    // The log of the last round belongs to a newer version of the file
                    File.Delete(FileHelper.GetLogFile(file.Filename));
                    File.WriteAllBytes(file.Filename, bytes);
                    using var db = Issue2953_Tests.Open(file.Filename, null, connection);
                    var threads = Enumerable.Range(0, 6).Select(number => new Thread(() =>
                    {
                        // A Shared connection opens another engine for each write: it does not see the damage
                        var writes = number == 0 && connection == ConnectionType.Direct;
                        for (var i = 0; i < 4; i++)
                        {
                            try
                            {
                                while (writes)
                                {
                                    db.BeginTrans();
                                    db.GetCollection("new").Insert(new BsonDocument { ["p"] = new string('p', 3000) });
                                    db.Commit();
                                    db.Checkpoint();
                                }
                                db.GetCollection("rows").FindAll().Count();
                            }
                            catch (Exception ex)
                            {
                                errors.Add(ex);
                            }
                        }
                    })).ToArray();
                    foreach (var thread in threads) thread.Start();
                    foreach (var thread in threads) thread.Join();
                }
#if DEBUG || TESTING
            }
            finally
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                PageBuffer.FinalizedInUse = inUse;
            }
#endif
            errors.Should().HaveCount(10 * 6 * 4);
            errors.Where(x => !(x is LiteException lite && lite.ErrorCode == LiteException.INVALID_DATAFILE_STATE) && !IsUncertainCommit(x)).Select(x => x.ToString()).Should().BeEmpty();

            // The close cut off the sync of a commit that is already in the log: its caller must hear that it can be durable
            static bool IsUncertainCommit(Exception ex) => ex is IOException && ex.Message == "WAL durable flush failed." &&
                (ex.InnerException is ObjectDisposedException || ex.InnerException is LiteException { ErrorCode: LiteException.INVALID_DATAFILE_STATE });
        }

#if DEBUG || TESTING
        [Fact]
        public void A_buffer_that_is_finalized_after_its_test_reports_to_the_hook_of_that_test()
        {
            var inUse = PageBuffer.FinalizedInUse;
            var reported = new ConcurrentBag<int>();
            PageBuffer.FinalizedInUse = reported.Add;
            try { LeavePageInUse(); }
            finally { PageBuffer.FinalizedInUse = inUse; }

            for (var i = 0; i < 50 && reported.IsEmpty; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(10);
            }

            reported.Should().Equal(1);

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void LeavePageInUse() => new PageBuffer(new byte[Constants.PAGE_SIZE], 0, 0).ShareCounter = 1;
        }

        [Theory]
        [InlineData("query", false)]
        [InlineData("query", true)]
        [InlineData("insert", false)]
        [InlineData("insert", true)]
        [InlineData("begin", false)]
        [InlineData("begin", true)]
        [InlineData("insert while it reads", false)]
        [InlineData("sort", false)]
        [InlineData("rollback", false)]
        public void An_operation_gets_the_damage_that_another_thread_finds_meanwhile(string operation, bool admitted)
        {
            using var file = new TempFile();
            Save(file.Filename);
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            var thread = Thread.CurrentThread;
            Exception found = null;
            Thread finding = null;

            if (operation == "rollback")
            {
                engine.BeginTrans();
                engine.Insert("new", Enumerable.Range(1, 5).Select(x => new BsonDocument { ["_id"] = x, ["p"] = new string('p', 7000) }).ToArray(), BsonAutoId.Int32);
                engine.SimulateDiskWriteFail = _ => FindDamage();
            }
            else if (operation == "sort") engine.BeforePageRead = (_, __) => FindDamage();
            else if (operation == "insert while it reads") { }
            else if (admitted) engine.GetMonitor().BeforeTransactionRegistration = FindDamage;
            else engine.SimulateBeforeTransactionAdmission = FindDamage;

            var error = Record.Exception(() =>
            {
                if (operation == "begin") engine.BeginTrans();
                else if (operation == "rollback") engine.Rollback();
                else if (operation.StartsWith("insert")) engine.Insert("new", Documents(), BsonAutoId.Int32);
                else
                {
                    var query = new Query();
                    if (operation == "sort") query.OrderBy.Add(new QueryOrder("$.v", Query.Ascending));
                    using var reader = engine.Query("others", query);
                    while (reader.Read()) { }
                }
            });

            finding?.Join(TimeSpan.FromMinutes(1)).Should().BeTrue();
            Issue2953_Tests.AssertDamage(found);
            // The close can meet the sync of the pages that a rollback gives back
            if (operation == "rollback" && error is IOException) error = error.InnerException;
            Issue2953_Tests.AssertDamage(error);
            error.Message.Should().Be(found.Message);

            IEnumerable<BsonDocument> Documents()
            {
                yield return new BsonDocument { ["_id"] = 1 };
                FindDamage();
                yield return new BsonDocument { ["_id"] = 2 };
            }

            void FindDamage()
            {
                if (Thread.CurrentThread != thread || finding != null) return;
                var finder = new Thread(() => found = Record.Exception(() =>
                {
                    using var reader = engine.Query("rows", new Query());
                    while (reader.Read()) { }
                }));
                finder.Start();
                // A write holds the lock of the log, for which the close of the engine waits
                if (operation == "rollback") SpinWait.SpinUntil(() => engine.State.Stopped, TimeSpan.FromMinutes(1)).Should().BeTrue();
                else finder.Join();
                finding = finder;
            }
        }
#endif

        [Fact]
        public void An_operation_that_a_failure_interrupts_gets_that_failure()
        {
            var failure = new FileNotFoundException("the device is gone");
            var state = new EngineState(null, new EngineSettings());
            Interrupted(new ObjectDisposedException("x")).Should().BeNull("nothing stopped the engine");
            state.StopAfter("A read", failure);

            foreach (var error in new Exception[]
            {
                new ObjectDisposedException("x"), new AggregateException(), new NotSupportedException(), new FileNotFoundException(), LiteException.EngineDisposed(),
                LiteException.LockTimeout("write", TimeSpan.Zero), LiteException.InvalidDatafileState("x"), new LiteException(0, "x")
            })
            {
                Interrupted(error)?.InnerException.Should().BeSameAs(failure, error.ToString());
                Interrupted(error).Should().NotBeNull(error.ToString());
            }

            Interrupted(new IOException()).Should().BeNull();
            Interrupted(failure).Should().BeNull("this thread found the failure itself");
            Interrupted(LiteException.IndexDuplicateKey("x", 1)).Should().BeNull();

            Exception Interrupted(Exception ex) => Record.Exception(() => state.ThrowIfInterrupted(ex));
        }

        [Fact]
        public void Disposing_the_connection_keeps_the_mark()
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, Issue2953_Reports_Tests.Legacy(db => db.GetCollection("a").Insert(Enumerable.Range(1, 40)
                .Select(x => new BsonDocument { ["_id"] = x })), Collation.Default));
            Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct).Dispose();
            var bytes = File.ReadAllBytes(file.Filename);
            var page = Issue2953_Reports_Tests.DataPages(bytes).First();
            page.Write((ushort)(page.ReadUInt16(BasePage.CalcLengthAddr(4)) + 64), BasePage.CalcLengthAddr(4));
            File.WriteAllBytes(file.Filename, bytes);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Shared))
            {
                // A new collection puts the header into the log
                db.GetCollection("b").Insert(new BsonDocument { ["_id"] = 1 });
                Issue2953_Tests.AssertDamage(Record.Exception(() => db.GetCollection("a").Delete(5)));
                AssertMarked(file.Filename);
            }

            AssertMarked(file.Filename);
            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);
            rebuilt.GetCollection("a").Count().Should().BeGreaterOrEqualTo(39);
            rebuilt.GetCollection("b").Count().Should().Be(1);
            File.Exists(backup.Name).Should().BeTrue();
        }

        private static void AssertMarked(string filename) =>
            TempFile.ReadAllBytesShared(filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(1);

        /// <summary>A file without page checksums, where one row near the end is damaged.</summary>
        private static void Save(string filename)
        {
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = filename, CompactStorage = CompactStorageMode.Legacy })))
            {
                db.GetCollection("others").Insert(new BsonDocument { ["_id"] = 1 });
                db.GetCollection("rows").Insert(Enumerable.Range(1, Count).Select(x => new BsonDocument { ["_id"] = x, ["name"] = "name-" + x, ["p"] = new string('p', 900) }));
                db.Checkpoint();
            }
            var bytes = File.ReadAllBytes(filename);
            var marker = System.Text.Encoding.ASCII.GetBytes("name-" + Damaged + "\0");
            var at = Enumerable.Range(0, bytes.Length / PAGE_SIZE).SelectMany(x => Enumerable.Range(x * PAGE_SIZE + 32, PAGE_SIZE - 64))
                .First(x => bytes[x] == marker[0] && marker.SequenceEqual(bytes.Skip(x).Take(marker.Length)));
            // the length of the text
            new BufferSlice(bytes, 0, bytes.Length).Write(-5, at - 4);
            var page = at / PAGE_SIZE * PAGE_SIZE;
            PageChecksum.Write(new BufferSlice(bytes, page, PAGE_SIZE));
            File.WriteAllBytes(filename, bytes);
        }
    }
}
