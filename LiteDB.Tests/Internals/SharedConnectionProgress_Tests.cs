#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using LiteDB.Utils;
using Xunit;

namespace LiteDB.Internals
{
    [Collection("SharedOneFilePublication")]
    public class SharedConnectionProgress_Tests
    {
        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["text"] = new string('p', 500) };

        private static string Ids(LiteDatabase db) => string.Join(",", db.GetCollection("c").FindAll().Select(d => d["_id"].AsInt32));

        // Storage whose directory cannot be synced: every commit leaves a fence that the next open has to look behind.
        [OneFileTheory]
        [InlineData(0, true)]
        [InlineData(22, false)]
        [InlineData(22, true)]
        public void A_read_after_an_idle_writer_sees_every_acknowledged_commit(int errno, bool readBetween)
        {
            using var file = new TempFile();
            NativeFileSync.SimulateDirectoryErrno = _ => errno;
            try
            {
                using var db = new LiteDatabase($"filename={file.Filename};connection=shared");
                db.GetCollection("c").Insert(Row(1));
                if (readBetween) Ids(db).Should().Be("1");
                db.GetCollection("c").Insert(Row(2));
                Thread.Sleep(500); // the writer's turn ends by itself after 100 ms
                Ids(db).Should().Be("1,2");
            }
            finally { NativeFileSync.SimulateDirectoryErrno = null; }
        }

        [OneFileTheory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_read_after_an_abandoned_transaction_sees_every_acknowledged_commit(bool durable)
        {
            using var file = new TempFile();
            using var db = new LiteDatabase($"filename={file.Filename};connection=shared;durable commits={durable}");
            var thread = new Thread(() =>
            {
                db.GetCollection("c").Insert(Row(1));
                Ids(db);
                db.GetCollection("c").Insert(Row(2));
                db.BeginTrans();
                db.GetCollection("c").Insert(Row(3));
            });
            thread.Start();
            thread.Join();
            Thread.Sleep(500);
            Ids(db).Should().Be("1,2");
        }

        // The abandoned mutex of a killed writer is reported once, also to a reader. Its range lock can go later (Windows).
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_write_waits_for_the_lock_of_a_killed_writer_whoever_came_first(bool readFirst)
        {
            using var files = new SharedOneFilePublicationFixture();
            using var engine = new SharedEngine(files.Settings);
            using var blocked = new SharedRangeLocks(files.Filename + "-shm");
            using var mutex = SharedMutexFactory.Create(SharedMutexNameFactory.Create(files.Filename, files.Settings.SharedMutexNameStrategy));
            var dead = new Thread(() => { mutex.WaitOne(); blocked.EnterWrite(); });
            dead.Start();
            dead.Join();
            var release = Task.Run(() => { Thread.Sleep(200); blocked.ExitWrite(); });
            try
            {
                if (readFirst) using (var reader = engine.Query("sentinel", new Query())) reader.Read().Should().BeTrue();
                engine.Update("docs", new[] { SharedOneFilePublicationFixture.Row(1, 1) }).Should().Be(1);
            }
            finally { release.Wait(); }
        }

        // Threads that read all the time are always waiting for the mutex: a write may only let those go first that came first.
        [OneFileFact]
        public void A_writer_lets_only_those_go_first_that_wait_already()
        {
            using var file = new TempFile();
            using var engine = new SharedEngine(new EngineSettings { Filename = file.Filename });
            Action Method(string name) => (Action)typeof(SharedEngine).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).CreateDelegate(typeof(Action), engine);
            Action add = Method("AddMutexWaiter"), remove = Method("RemoveMutexWaiter"), wait = Method("WaitForMutexWaiters");
            add();
            add();
            var writer = new Thread(() => wait()) { IsBackground = true };
            writer.Start();
            SpinWait.SpinUntil(() => (writer.ThreadState & ThreadState.WaitSleepJoin) != 0, 10000).Should().BeTrue();
            add();
            remove();
            writer.Join(100).Should().BeFalse("one of the two still waits");
            add();
            remove();
            writer.Join(10000).Should().BeTrue("both are gone, the two others came later");
            remove();
            remove();
        }

        // The reader began before the handle, reads more than fits into memory, and ends while the handle reads its input from it.
        [OneFileTheory]
        [InlineData("connection=direct", false)]
        [InlineData("connection=shared", false)]
        [InlineData("connection=shared", true)]
        [InlineData("connection=shared;shared one file=false", false)]
        [InlineData("connection=shared;shared one file=false", true)]
        public void An_ordinary_reader_can_end_inside_the_input_of_a_handle(string mode, bool otherConnection)
        {
            using var file = new TempFile();
            using var db = new LiteDatabase($"filename={file.Filename};{mode}");
            using var peer = new LiteDatabase($"filename={file.Filename};{mode}");
            db.GetCollection("a").Insert(Enumerable.Range(1, 2000).Select(Row));
            peer.GetCollection("a").Count().Should().Be(2000);

            using (var rows = (otherConnection ? peer : db).GetCollection("a").FindAll().GetEnumerator())
            {
                rows.MoveNext().Should().BeTrue();
                IEnumerable<BsonDocument> Rest() { while (rows.MoveNext()) yield return rows.Current; }
                using var transaction = db.BeginTransaction();
                transaction.GetCollection("b").Insert(Rest()).Should().Be(1999);
                transaction.Commit();
            }

            db.GetCollection("b").Count().Should().Be(1999);
        }

        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void The_last_Dispose_empties_the_log_also_when_the_writing_thread_has_ended(bool ended)
        {
            for (var round = 0; round < 3; round++)
            {
                using var file = new TempFile();
                var db = new LiteDatabase($"filename={file.Filename};connection=shared;shared linger=0;durable commits=false");
                using var wrote = new ManualResetEventSlim();
                using var end = new ManualResetEventSlim(ended);
                var thread = new Thread(() =>
                {
                    for (var i = 1; i <= 10; i++) db.GetCollection("c").Insert(Row(i));
                    wrote.Set();
                    end.Wait();
                });
                thread.Start();
                wrote.Wait();
                if (ended) thread.Join();
                db.Dispose();
                end.Set();
                thread.Join();
                var log = new FileInfo(FileHelper.GetLogFile(file.Filename));
                (log.Exists ? log.Length : 0).Should().Be(0);
            }
        }

        [OneFileFact]
        public void A_timeout_at_the_mutex_names_the_whole_limit()
        {
            using var file = new TempFile();
            var name = "litedb-limit-" + Guid.NewGuid().ToString("N");
            using var main = new Mutex(false, name);
            using var turn = new Mutex(false, name + ".Turn");
            using var held = new ManualResetEventSlim();
            using var end = new ManualResetEventSlim();
            var holder = new Thread(() => { main.WaitOne(); held.Set(); end.Wait(); main.ReleaseMutex(); });
            holder.Start();
            held.Wait();
            try
            {
                Action wait = () => new SharedMutexTurnstile(turn).WaitCancellable(main, TimeSpan.FromMilliseconds(50), CancellationToken.None, null, TimeSpan.FromSeconds(7));
                wait.Should().Throw<LiteException>().WithMessage("*00:00:07*").Which.ErrorCode.Should().Be(LiteException.LOCK_TIMEOUT);
            }
            finally { end.Set(); holder.Join(); }
        }

        [OneFileFact]
        public void A_read_only_file_system_counts_as_missing_permission()
        {
            var error = new IOException("open failed");
            DatabaseLockFile.IsPermissionFailure(error).Should().BeFalse();
            foreach (var errno in new[] { 1, 30 })
            {
                error.Data[SharedLockFile.ErrnoKey] = errno;
                DatabaseLockFile.IsPermissionFailure(error).Should().BeTrue();
            }
            error.Data[SharedLockFile.ErrnoKey] = 28; // no space
            DatabaseLockFile.IsPermissionFailure(error).Should().BeFalse();
        }
    }
}
#endif
