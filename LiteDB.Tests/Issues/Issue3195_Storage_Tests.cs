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
                var transaction = engine.GetMonitor().GetThreadTransaction();
                var most = 0;
                var reads = 0;
                engine.SimulateDiskReadFail = page =>
                {
                    reads++;
                    most = Math.Max(most, transaction.Snapshots.Sum(x => x.LocalPages.Count));
                };
                col.Delete(5000);
                engine.SimulateDiskReadFail = null;
                reads.Should().BeGreaterThan(40, "the primary key alone fills more pages");
                // finding the row to delete can hold more pages than the limit. Without a limit the read-ahead adds 60.
                most.Should().BeLessThan(40);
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

            db.BeginTrans();
            col.Update(col.FindById(600));
            var transaction = engine.GetMonitor().GetThreadTransaction();
            var most = 0;
            var seen = 0;
            var query = col.Query();
            if (skipsRows) query.Where("n > 0");
            if (sorted) query.OrderBy("n + 0");

            foreach (var row in query.ToEnumerable())
            {
                if (++seen == 1 && change) col.Delete(600);
                // no row matches anymore: the rest of the loop is one step
                if (seen == 1 && skipsRows) col.UpdateMany("{ n: 0 }", "_id > 0").Should().Be(change ? 599 : 600);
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
                () => new NotSupportedException("injected"),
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

        public enum Damage { Document, FilteredDocument, IndexNode, IndexKey, SortedKey, GroupedKey, IncludedKey }

        [Theory]
        [InlineData(Damage.Document)]
        [InlineData(Damage.FilteredDocument)]
        [InlineData(Damage.IndexNode)]
        [InlineData(Damage.IndexKey)]
        [InlineData(Damage.SortedKey)]
        [InlineData(Damage.GroupedKey)]
        [InlineData(Damage.IncludedKey)]
        public void Damage_met_while_reading_ahead_prevents_the_change(Damage damage)
        {
            using var data = new MemoryStream();
            using var engine = new LiteEngine(new EngineSettings { DataStream = data, TransactionPageLimit = 8 });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var col = Fill(db, 3000, 100);
            if (damage == Damage.IncludedKey)
            {
                db.GetCollection("others").Insert(Enumerable.Range(1, 3000).Select(i => new BsonDocument { ["_id"] = i, ["v"] = 1 }));
                col.UpdateMany("{ o: { $id: _id, $ref: 'others' } }", "_id > 0");
            }
            db.Checkpoint();

            db.BeginTrans();
            col.Update(col.FindById(3000));
            var query = col.Query();
            if (damage == Damage.Document) query.Where("LENGTH(UPPER(payload) + n) > 0");
            if (damage == Damage.FilteredDocument) query.Where("n > 0");
            // the test can only damage pages of a write snapshot
            if (damage == Damage.IncludedKey) db.GetCollection("others").Delete(3000);
            if (damage == Damage.IncludedKey) query.Include("$.o").Where("$.o.v = 1");
            var result = damage == Damage.SortedKey ? query.OrderBy("_id + 0").Select("{ _id }") :
                damage == Damage.GroupedKey ? query.GroupBy("_id - _id % 1500").Select("{ k: @key, a: (*._id ANY = 1700), c: SUM(*._id) }") : query;
            if (damage == Damage.SortedKey || damage == Damage.GroupedKey) result.GetPlan()["lookup"]["loader"].AsString.Should().Be("index");
            using var rows = result.ToEnumerable().GetEnumerator();
            rows.MoveNext().Should().BeTrue();

            var included = engine.GetMonitor().GetThreadTransaction().Snapshots.FirstOrDefault(x => x.CollectionName == "others")?.CollectionPage.PageID;
            var reads = 0;
            var damaged = 0;
            engine.SimulateDiskReadFail = buffer =>
            {
                var type = (PageType)buffer[BasePage.P_PAGE_TYPE];
                if (included != null && buffer.ReadUInt32(BasePage.P_COL_ID) != included) return;
                if (type != (damage >= Damage.IndexNode ? PageType.Index : PageType.Data)) return;
                // pages of the included index are read in any order, and the delete needs none of them
                if (damage == Damage.IncludedKey ? ++reads < 10 : ++reads != 10) return;
                // bytes that a file without checksums, or a fault in memory, would show only while decoding
                if (damage >= Damage.IndexNode)
                {
                    var page = new IndexPage(buffer);
                    foreach (var index in page.GetUsedIndexs())
                    {
                        var node = page.Get(index);
                        if (node[1] > 1) continue; // only a scan reaches the others, the search for row 2 does not
                        if (damage == Damage.IndexNode) node[1] = 0; // its levels
                        else node[12 + node[1] * 10] = 0x3E; // the type of its key, after two addresses per level
                    }
                }
                else
                {
                    for (var i = 33; i < 8000; i++)
                        if (buffer[i] == 'n' && buffer[i + 1] == 0 && buffer[i - 1] == 0x10) buffer[i - 1] = 0x7E; // the type of the field
                }
                damaged++;
            };
            Action delete = () => col.Delete(2);
            var error = delete.Should().Throw<Exception>().Which;
            engine.SimulateDiskReadFail = null;
            damaged.Should().BeGreaterThan(0, "{0}", error);

            Action next = () => rows.MoveNext();
            next.Should().Throw<Exception>();
        }

        [Fact]
        public void Failure_to_open_an_included_collection_while_reading_ahead_prevents_the_change()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            foreach (var name in new[] { "a", "b" }) db.GetCollection(name).Insert(new BsonDocument { ["_id"] = 1, ["v"] = 1 });
            var col = db.GetCollection("rows");
            // only the last row refers to the other collection
            col.Insert(Enumerable.Range(1, 10).Select(i => new BsonDocument { ["_id"] = i, ["o"] = new BsonDocument { ["$id"] = 1, ["$ref"] = i == 10 ? "b" : "a" } }));
            db.Checkpoint();

            db.BeginTrans();
            col.Update(col.FindById(1));
            using var rows = col.Query().Include("$.o").Where("$.o.v = 1").ToEnumerable().GetEnumerator();
            rows.MoveNext().Should().BeTrue();

            engine.SimulateDiskReadFail = buffer =>
            {
                if ((PageType)buffer[BasePage.P_PAGE_TYPE] == PageType.Collection) throw new UnauthorizedAccessException("injected");
            };
            Action delete = () => col.Delete(5);
            delete.Should().Throw<UnauthorizedAccessException>();
        }

        [Fact]
        public void Failure_while_a_group_is_read_again_is_not_replaced_by_a_later_query_error()
        {
            // the group is loaded again for COUNT, after ANY left it half read; row 55 fails the condition
            for (var fail = 1; fail <= 60; fail++)
            {
                using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), TransactionPageLimit = 8 });
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                var col = db.GetCollection("rows");
                col.EnsureIndex("g");
                col.Insert(Enumerable.Range(0, 60).Select(i => new BsonDocument
                {
                    ["_id"] = i + 1, ["g"] = i / 30, ["n"] = i % 30, ["t"] = i == 54 ? "zz" : "2020-01", ["payload"] = new string('x', 7000)
                }));
                db.Checkpoint();

                db.BeginTrans();
                col.Update(col.FindById(60));
                using var rows = col.Query().Where("SUBSTRING(t, 0, 4) = '2020'").GroupBy("g")
                    .Select("{ k: @key, a: (*.n ANY = 15), c: COUNT(*) }").ToEnumerable().GetEnumerator();
                rows.MoveNext().Should().BeTrue();

                var reads = 0;
                engine.SimulateDiskReadFail = page => { if (++reads == fail) throw new UnauthorizedAccessException("injected"); };
                Exception error = null;
                try { col.Delete(59); }
                catch (Exception ex) { error = ex; }

                if (reads < fail) error.Should().BeNull();
                else error.Should().BeOfType<UnauthorizedAccessException>("read {0} failed", fail);
            }
        }

        [Fact]
        public void Reading_a_plain_scan_ahead_loads_no_document()
        {
            using var db = new LiteDatabase(":memory:");
            var col = Fill(db, 100);

            db.BeginTrans();
            col.Update(col.FindById(100));
            using var rows = col.FindAll().GetEnumerator();
            rows.MoveNext().Should().BeTrue();
            BorrowedQueryDiagnostics.Reset();
            col.Insert(new BsonDocument { ["_id"] = 200 });

            BorrowedQueryDiagnostics.DocumentsMaterialized.Should().Be(0);
            db.Rollback();
        }

        [Theory]
        [InlineData("n")]
        [InlineData("_id")]
        public void Index_only_sort_loads_no_document_until_another_row_changes(string field)
        {
            using var db = new LiteDatabase(":memory:");
            var col = Fill(db, 100);
            col.EnsureIndex("n");
            var loaded = 0L;

            db.BeginTrans();
            col.Update(col.FindById(100));
            BorrowedQueryDiagnostics.Reset();
            using var rows = col.Query().OrderBy(field + " + 0").Select($"{{ {field} }}").ToEnumerable().GetEnumerator();
            for (var i = 0; i < 50; i++) rows.MoveNext().Should().BeTrue();
            loaded = BorrowedQueryDiagnostics.DocumentsMaterialized;
            col.Delete(60);
            var rest = 0;
            while (rows.MoveNext()) rest++;
            db.Commit();

            loaded.Should().Be(0);
            rest.Should().Be(49);
        }

        private sealed class FailingStream : MemoryStream
        {
            public bool Fail;

            public override int Read(byte[] buffer, int offset, int count) =>
                Fail ? throw new UnauthorizedAccessException("injected") : base.Read(buffer, offset, count);

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (Fail) throw new UnauthorizedAccessException("injected");
                base.Write(buffer, offset, count);
            }
        }

        [Fact]
        public void Failed_write_of_the_transaction_while_reading_ahead_prevents_the_change()
        {
            using var log = new FailingStream();
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = log, TransactionPageLimit = 8 });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var col = Fill(db, 600, 1000);

            db.BeginTrans();
            col.UpdateMany("{ n: 0 }", "_id > 590");
            using var rows = col.Find("n >= 0").GetEnumerator();
            rows.MoveNext().Should().BeTrue();

            log.Fail = true;
            Action delete = () => col.Delete(150);
            delete.Should().Throw<UnauthorizedAccessException>();
            log.Fail = false;

            Action next = () => rows.MoveNext();
            next.Should().Throw<Exception>();
            col.Count("n > 0").Should().Be(600, "the transaction was rolled back");
        }

        [Fact]
        public void Failure_of_the_sort_file_while_reading_ahead_prevents_the_change()
        {
            using var sort = new FailingStream();
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), TempStream = sort });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var col = Fill(db, 6000, 400);

            db.BeginTrans();
            col.Update(col.FindById(6000));
            using var rows = col.Query().GroupBy("payload + STRING(n)").Select("{ k: @key }").ToEnumerable().GetEnumerator();
            rows.MoveNext().Should().BeTrue();
            sort.Length.Should().BeGreaterThan(0, "the sort must need its file");

            sort.Fail = true;
            Action delete = () => col.Delete(150);
            delete.Should().Throw<UnauthorizedAccessException>();
            sort.Fail = false;

            col.Count().Should().Be(6000);
        }
    }
}
