using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Loops that change their own collection keep the page limit of the transaction, and a failure to read the file
    /// while the rest of the result is read stops the change.
    /// </summary>
    public class Issue3195_Storage_Tests
    {
        private static ILiteCollection<BsonDocument> Fill(ILiteDatabase db, int count, int payload = 0)
        {
            var col = db.GetCollection("rows");
            col.Insert(Enumerable.Range(1, count).Select(i => new BsonDocument { ["_id"] = i, ["n"] = i, ["payload"] = new string('x', payload) }));
            return col;
        }

        [Fact]
        public void Changing_only_the_returned_row_reads_nothing_ahead()
        {
            using var data = new MemoryStream();
            using var engine = new LiteEngine(new EngineSettings { DataStream = data });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var col = Fill(db, 400, 3000);

            db.BeginTrans();
            col.Update(col.FindById(400));
            var transaction = engine.GetMonitor().GetThreadTransaction();
            transaction.Safepoint();
            var reads = 0;
            foreach (var row in col.Query().Where("LENGTH(payload) > 0").ToEnumerable())
            {
                if (++reads == 10) break;
                if (reads % 2 == 0) col.Delete(row["_id"]);
                else col.Update(row);
            }
            // 400 rows need more than 150 data pages
            transaction.Snapshots.Sum(x => x.LocalPages.Count).Should().BeLessThan(40);
            db.Rollback();
        }

        [Fact]
        public void Reading_ahead_keeps_the_page_limit_of_the_transaction()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), TransactionPageLimit = 8 });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var col = Fill(db, 10000);

            db.BeginTrans();
            col.Update(col.FindById(10000));
            using (var rows = col.FindAll().GetEnumerator())
            {
                rows.MoveNext().Should().BeTrue();
                col.Delete(5000);
                // the primary key alone fills more than 40 pages
                engine.GetMonitor().GetThreadTransaction().Snapshots.Sum(x => x.LocalPages.Count).Should().BeLessThan(20);
            }
            db.Rollback();
        }

        [Theory]
        [InlineData(false, false, false)]
        [InlineData(false, true, false)]
        [InlineData(true, false, false)]
        [InlineData(false, false, true)]
        [InlineData(false, true, true)]
        public void Whole_loop_keeps_the_page_limit_of_the_transaction(bool sorted, bool change, bool skipsRows)
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), TransactionPageLimit = 8 });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var col = Fill(db, 600, 3000);
            var others = db.GetCollection("others");
            others.Insert(new BsonDocument { ["_id"] = 1, ["v"] = 1 });
            if (skipsRows) col.UpdateMany("{ o: { $id: 1, $ref: 'others' } }", "_id > 0");

            db.BeginTrans();
            col.Update(col.FindById(600));
            others.Update(others.FindById(1));
            var transaction = engine.GetMonitor().GetThreadTransaction();
            var most = 0;
            var seen = 0;
            var query = col.Query();
            if (skipsRows) query.Include("$.o").Where("$.o.v = 1");
            if (sorted) query.OrderBy("n + 0");

            foreach (var row in query.ToEnumerable())
            {
                if (++seen == 1 && change) col.Delete(600);
                // no row matches anymore: the rest of the loop is one step
                if (seen == 1 && skipsRows) others.Update(new BsonDocument { ["_id"] = 1, ["v"] = 2 });
                most = Math.Max(most, Pages());
            }
            most = Math.Max(most, Pages());
            db.Rollback();

            seen.Should().Be(skipsRows ? 1 : change ? 599 : 600);
            most.Should().BeLessThan(25, "600 rows need about 300 pages");

            int Pages() => transaction.Snapshots.Sum(x => x.LocalPages.Count);
        }

        public static IEnumerable<object[]> Failures() =>
            from error in new Func<Exception>[]
            {
                () => new IOException("injected"),
                () => LiteException.InvalidDatafileState("injected"),
                () => new UnauthorizedAccessException("injected"), // from a caller's stream
                () => new ObjectDisposedException("injected"),
                () => new NullReferenceException("injected"), // from damaged bytes
            }
            from grouped in new[] { false, true }
            from leave in new[] { false, true }
            select new object[] { error().GetType(), error, grouped, leave };

        [Theory]
        [MemberData(nameof(Failures), DisableDiscoveryEnumeration = true)]
        public void Failure_while_reading_ahead_changes_nothing_and_ends_the_loop(Type type, Func<Exception> error, bool grouped, bool leave)
        {
            using var file = new TempFile();
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, TransactionPageLimit = 8 }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var col = Fill(db, 200, 3000);
                db.Checkpoint();
                var fails = 0;

                db.BeginTrans();
                col.Update(col.FindById(200));
                var query = col.Query().Where("LENGTH(payload) > 0");
                var result = grouped ? query.GroupBy("_id").Select("{ _id: @key }").ToEnumerable() : query.ToEnumerable();
                using var rows = result.GetEnumerator();
                rows.MoveNext().Should().BeTrue();

                // once and late: the write itself could read its pages, so only the read-ahead can report it
                engine.SimulateDiskReadFail = page => { if (++fails == 20) throw error(); };
                Action delete = () => col.Delete(150);
                delete.Should().Throw<Exception>().Which.Should().BeOfType(type);
                engine.SimulateDiskReadFail = null;

                if (!leave)
                {
                    // a loop that caught the error must not look complete
                    Action next = () => rows.MoveNext();
                    next.Should().Throw<Exception>();
                }
            }

            using var reopened = new LiteDatabase(file.Filename);
            reopened.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(Enumerable.Range(1, 200));
        }
    }
}
