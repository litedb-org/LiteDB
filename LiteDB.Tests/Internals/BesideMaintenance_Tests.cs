using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Direct;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>Calls of one thread beside a Rebuild or a dropped collection of another one.</summary>
    [Collection("DirectProcessHost")]
    public class BesideMaintenance_Tests
    {
        /// <summary>
        /// A thread left a transaction or a result open, and a Rebuild waits for it. Dispose ends both (D-38)
        /// and does not wait until the Rebuild gives up by itself.
        /// </summary>
        [Theory]
        [InlineData("connection=direct", false)]
        [InlineData("connection=direct", true)]
        [InlineData("connection=shared", false)]
        public void Dispose_ends_a_waiting_rebuild(string mode, bool reader)
        {
            using var file = new TempFile();
            using var db = new LiteDatabase("filename=" + file.Filename + ";" + mode);
            db.Timeout = TimeSpan.FromSeconds(20);
            for (var i = 1; i <= 300; i++) db.GetCollection("a").Insert(new BsonDocument { ["_id"] = i, ["t"] = new string('x', 500) });

            using var end = new ManualResetEventSlim();
            using var ready = new ManualResetEventSlim();
            var idle = new Thread(() =>
            {
                if (!reader) { db.BeginTrans(); db.GetCollection("a").Insert(new BsonDocument { ["_id"] = 1000 }); }
                var rows = reader ? db.GetCollection("a").FindAll().GetEnumerator() : null;
                rows?.MoveNext();
                ready.Set();
                end.Wait();
            });
            idle.Start();
            ready.Wait();

            var rebuilding = new Thread(() => Record.Exception(() => db.Rebuild()));
            rebuilding.Start();
            Thread.Sleep(300);
            var clock = Stopwatch.StartNew();
            db.Dispose();
            var waited = clock.Elapsed;
            rebuilding.Join();
            end.Set();
            idle.Join();
            using (var again = new LiteDatabase(file.Filename)) again.GetCollection("a").Count().Should().Be(300);
            waited.Should().BeLessThan(TimeSpan.FromSeconds(15));
        }

        /// <summary>The same when a call is running that no Dispose can end: it is inside the input of the application.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Dispose_beside_a_running_call_ends_a_waiting_rebuild(bool byTheCall)
        {
            using var file = new TempFile();
            var db = new LiteDatabase(file.Filename);
            db.Timeout = TimeSpan.FromSeconds(20);
            db.GetCollection("a").Insert(new BsonDocument { ["_id"] = 1 });
            using var inside = new ManualResetEventSlim();
            using var goOn = new ManualResetEventSlim();
            var waited = TimeSpan.Zero;
            Exception refused = null;
            var rebuilding = new Thread(() => refused = Record.Exception(() => db.Rebuild()));
            void DisposeBesideRebuild()
            {
                rebuilding.Start();
                Thread.Sleep(300);
                var clock = Stopwatch.StartNew();
                db.Dispose();
                waited = clock.Elapsed;
            }
            IEnumerable<BsonDocument> Input()
            {
                yield return new BsonDocument { ["_id"] = 2 };
                if (byTheCall) DisposeBesideRebuild();
                else { inside.Set(); goOn.Wait(); }
                yield return new BsonDocument { ["_id"] = 3 };
            }
            Exception ended = null;
            var call = new Thread(() => ended = Record.Exception(() => db.GetCollection("a").Insert(Input())));
            call.Start();
            if (!byTheCall)
            {
                inside.Wait();
                DisposeBesideRebuild();
                goOn.Set();
            }
            call.Join();
            rebuilding.Join();
            waited.Should().BeLessThan(TimeSpan.FromSeconds(15));
            refused.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            ended.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            using var again = new LiteDatabase(file.Filename);
            again.GetCollection("a").Count().Should().Be(1);
        }

        /// <summary>A rollback in Dispose that cannot write closes the file all the same.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Dispose_whose_rollback_fails_closes_the_file(bool rebuild)
        {
            using var file = new TempFile();
            var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.Timeout = TimeSpan.FromSeconds(20);
            void Insert(int from, int to)
            {
                for (var i = from; i <= to; i++) db.GetCollection("a").Insert(new BsonDocument { ["_id"] = i, ["t"] = new string('x', 500) });
            }
            Insert(1, 300);
            using var ready = new ManualResetEventSlim();
            using var end = new ManualResetEventSlim();
            var idle = new Thread(() => { db.BeginTrans(); Insert(1000, 1300); ready.Set(); end.Wait(); });
            idle.Start();
            ready.Wait();
            var rebuilding = new Thread(() => Record.Exception(() => engine.Rebuild(null)));
            if (rebuild) { rebuilding.Start(); Thread.Sleep(300); }
            engine.SimulateDiskWriteFail = _ => throw new IOException("No space left on device");
            Record.Exception(() => engine.Dispose());
            if (rebuild) rebuilding.Join();
            end.Set();
            idle.Join();
            using var again = new LiteDatabase("connection=shared;filename=" + file.Filename);
            again.GetCollection("a").Count().Should().Be(300);
        }

        /// <summary>Between the beginning of a Dispose and its release of the file no maintenance of this database starts.</summary>
        [Fact]
        public void No_maintenance_starts_once_dispose_has_begun()
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            object Field(string name) => typeof(LiteEngine).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
            ((DirectProcessHost)Field("_host")).BeginDispose((DirectFacadeLifetime)Field("_lifetime"));
            engine.Invoking(x => x.Rebuild(null)).Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            engine.Invoking(x => x.Checkpoint()).Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
        }

        /// <summary>EnsureIndex reads $indexes of the whole database while another thread drops a collection of its own.</summary>
        [Fact]
        public void EnsureIndex_succeeds_while_another_collection_is_dropped()
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            for (var i = 0; i < 20; i++) db.GetCollection("fixed" + i).Insert(new BsonDocument { ["_id"] = 1, ["x"] = 1 });
            var errors = new ConcurrentQueue<Exception>();
            var stop = false;
            var other = new Thread(() =>
            {
                while (!Volatile.Read(ref stop))
                {
                    db.GetCollection("tmp").Upsert(new BsonDocument { ["_id"] = 1 });
                    db.DropCollection("tmp");
                }
            });
            other.Start();
            try
            {
                var clock = Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < 3000 && errors.IsEmpty)
                {
                    var error = Record.Exception(() =>
                    {
                        db.GetCollection("fixed1").EnsureIndex("x");
                        using var pages = db.Execute("SELECT $ FROM $page_list");
                        while (pages.Read()) { }
                    });
                    if (error != null) errors.Enqueue(error);
                }
            }
            finally
            {
                Volatile.Write(ref stop, true);
                other.Join();
            }
            errors.Should().BeEmpty();
        }
    }
}
