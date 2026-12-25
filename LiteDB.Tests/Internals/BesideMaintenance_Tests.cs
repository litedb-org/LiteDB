using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using FluentAssertions;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>Calls of one thread beside a Rebuild or a dropped collection of another one.</summary>
    [Collection("DirectProcessHost")]
    public class BesideMaintenance_Tests
    {
        /// <summary>
        /// A thread left a transaction or a result open, and a Rebuild waits for it. Dispose ends it (D-38)
        /// and does not wait until the Rebuild gives up.
        /// </summary>
        [Theory]
        [InlineData("connection=direct", false)]
        [InlineData("connection=direct", true)]
        [InlineData("connection=shared", false)]
        public void Dispose_ends_what_a_waiting_rebuild_waits_for(string mode, bool reader)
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
