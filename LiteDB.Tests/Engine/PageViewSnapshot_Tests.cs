using System;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// $dump and $page_list show the pages their snapshot can see. The live header already names pages that an
    /// open transaction has added; reading one of them must neither stop the database nor end the transaction.
    /// </summary>
    public class PageViewSnapshot_Tests
    {
        private static BsonDocument[] Read(LiteDatabase db, string view) =>
            db.Execute("SELECT $ FROM " + view).ToEnumerable().Select(x => x.AsDocument).ToArray();

        private static string[] Pages(LiteDatabase db, string view) =>
            Read(db, view).Select(x => $"{x["pageID"].AsInt32}:{x["pageType"].AsString}").ToArray();

        private static BsonDocument Doc(int id, int size) => new BsonDocument { ["_id"] = id, ["data"] = new byte[size] };

        // Not a pool thread: the transaction must be committed by the thread that began it.
        private static string[] OnOtherThread(Func<string[]> read)
        {
            string[] result = null;
            Exception error = null;
            var thread = new Thread(() =>
            {
                try { result = read(); }
                catch (Exception ex) { error = ex; }
            }) { IsBackground = true };
            thread.Start();
            thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
            error.Should().BeNull();
            return result;
        }

        [Theory]
        [InlineData("$dump", false, false)]
        [InlineData("$dump", true, false)]
        [InlineData("$page_list", false, false)]
        [InlineData("$page_list", true, false)]
        [InlineData("$dump", false, true)]
        [InlineData("$dump", true, true)]
        [InlineData("$page_list", false, true)]
        [InlineData("$page_list", true, true)]
        public void A_page_view_beside_an_open_transaction_shows_only_its_snapshot(string view, bool otherThread, bool freePages)
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename))
            {
                var col = db.GetCollection("col");
                col.Insert(Doc(1, 100));
                col.Insert(Doc(2, freePages ? 60_000 : 100));
                if (freePages) col.Delete(2);
                db.Checkpoint();
                var before = Pages(db, view);
                var last = Read(db, "$database").Single()["lastPageID"].AsInt32;

                db.BeginTrans().Should().BeTrue();
                col.Insert(Doc(3, 200_000));
                db.GetCollection("added").Insert(Doc(1, 100));
                var added = Read(db, "$database").Single()["lastPageID"].AsInt32;
                added.Should().BeGreaterThan(last, "the transaction must add pages past the end of the data file");

                Func<string[]> pages = () => Pages(db, view);
                Func<string[]> single = () => Pages(db, $"{view}({added})");
                var seen = otherThread ? OnOtherThread(pages) : pages();
                // The transaction's own thread reads the collection lists through the transaction itself.
                if (view == "$dump" || otherThread) seen.Should().Equal(before);
                else seen.Should().Contain(before.Where(x => !x.EndsWith(":Empty")));
                (otherThread ? OnOtherThread(single) : single()).Should().BeEmpty();

                db.Commit().Should().BeTrue("reading a page view must not end the transaction");
                col.Count().Should().Be(freePages ? 2 : 3);
                col.FindById(3)["data"].AsBinary.Length.Should().Be(200_000);
                Pages(db, "$dump").Length.Should().Be(added + 1, "committed pages are visible");
                Pages(db, view);
            }

            using var reopened = new LiteDatabase(file.Filename);
            reopened.GetCollection("col").Count().Should().Be(freePages ? 2 : 3);
            reopened.GetCollection("added").Count().Should().Be(1);
        }

        [Theory]
        [InlineData("$dump")]
        [InlineData("$page_list")]
        public void A_page_view_after_a_rollback_shows_every_page(string view)
        {
            using var db = new LiteDatabase(":memory:");
            db.GetCollection("col").Insert(Doc(1, 100));
            db.BeginTrans();
            db.GetCollection("col").Insert(Doc(2, 200_000));
            Pages(db, view);
            db.Rollback().Should().BeTrue();

            var last = Read(db, "$database").Single()["lastPageID"].AsInt32;
            Pages(db, "$dump").Length.Should().Be(last + 1);
            Pages(db, "$page_list").Count(x => x.EndsWith(":Empty")).Should().BeGreaterThan(20);
            db.GetCollection("col").Count().Should().Be(1);
        }

        [Theory]
        [InlineData("$dump(-1)")]
        [InlineData("$dump(1000000)")]
        [InlineData("$page_list(1000000)")]
        public void A_page_that_does_not_exist_lists_nothing(string view)
        {
            using var db = new LiteDatabase(":memory:");
            db.GetCollection("col").Insert(Doc(1, 100));
            Read(db, view).Should().BeEmpty();
            db.GetCollection("col").Count().Should().Be(1);
        }

        [Fact]
        public void A_dump_skips_unused_pages_of_a_preallocated_file()
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, InitialSize = 8192 * 500 });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("col").Insert(Doc(1, 100));
            db.Checkpoint();
            var before = Pages(db, "$dump");
            db.BeginTrans();
            db.GetCollection("col").Insert(Doc(2, 200_000));
            Pages(db, "$dump").Should().Equal(before);
            db.Commit().Should().BeTrue();
        }

        [Fact]
        public void A_page_list_inside_a_transaction_names_each_page_once_and_leaves_it_writable()
        {
            using var file = new TempFile();
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, TransactionPageLimit = 4 }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var col = db.GetCollection("col");
                col.EnsureIndex("v");
                // Free pages for the transaction to take while it writes pages before its end.
                col.Insert(Enumerable.Range(1, 60).Select(i => Doc(i, 20_000)));
                col.DeleteMany("_id > 5");
                db.GetCollection("other").Insert(Doc(1, 100));
                db.Checkpoint();

                db.BeginTrans();
                for (var id = 100; id < 130; id++)
                {
                    col.Insert(Doc(id, id % 3 == 0 ? 20_000 : 500));
                    var pages = Pages(db, "$page_list");
                    pages.Should().OnlyHaveUniqueItems();
                    pages.Select(x => x.Split(':')[0]).Should().OnlyHaveUniqueItems();
                    db.GetCollection("other").Insert(Doc(id, 100));
                    col.Update(new BsonDocument { ["_id"] = 1, ["v"] = id, ["data"] = new byte[id * 10] }).Should().BeTrue();
                    if (id % 10 == 0) col.DeleteMany("_id = @0", id - 5);
                }
                db.Commit().Should().BeTrue();
                col.Count().Should().Be(5 + 30 - 2);
            }
            using var reopened = new LiteDatabase(file.Filename);
            reopened.GetCollection("col").Count("v = 129").Should().Be(1);
            reopened.GetCollection("other").Count().Should().Be(31);
            Pages(reopened, "$page_list").Should().OnlyHaveUniqueItems();
        }

        [Fact]
        public void A_page_list_names_a_reused_page_once_before_the_transaction_has_written_it()
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            var col = db.GetCollection("col");
            col.Insert(Doc(1, 200_000));
            col.Delete(1);
            db.Checkpoint();
            Pages(db, "$page_list").Count(x => x.EndsWith(":Empty")).Should().BeGreaterThan(20);

            db.BeginTrans();
            col.Insert(Doc(2, 60_000));
            Pages(db, "$page_list").Select(x => x.Split(':')[0]).Should().OnlyHaveUniqueItems();
            // Another reader still sees the pages as they were.
            OnOtherThread(() => Pages(db, "$page_list")).Select(x => x.Split(':')[0]).Should().OnlyHaveUniqueItems();
            db.Commit().Should().BeTrue();
        }

        [Fact]
        public void A_page_list_reports_a_link_behind_the_end_of_the_file()
        {
            using var file = new TempFile();
            int first;
            using (var db = new LiteDatabase(file.Filename))
            {
                db.GetCollection("col").Insert(Doc(1, 200_000));
                db.GetCollection("col").Delete(1);
                db.Checkpoint();
                first = Read(db, "$page_list").First(x => x["pageType"] == "Empty")["pageID"].AsInt32;
            }
            using (var stream = File.Open(file.Filename, FileMode.Open))
            {
                var page = new byte[8192];
                stream.Position = first * 8192L;
                stream.Read(page, 0, page.Length).Should().Be(page.Length);
                BitConverter.GetBytes(1_000_000u).CopyTo(page, BasePage.P_NEXT_PAGE_ID);
                PageChecksum.Write(new BufferSlice(page, 0, page.Length));
                stream.Position = first * 8192L;
                stream.Write(page, 0, page.Length);
            }

            using var damaged = new LiteDatabase(file.Filename);
            Action read = () => Read(damaged, "$page_list");
            read.Should().Throw<LiteException>().WithMessage("*page list links to a page behind the end*");
        }

        [Fact]
        public void A_dump_shows_the_pages_its_own_transaction_has_written()
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, TransactionPageLimit = 4 });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("col").Insert(Doc(1, 100));
            db.Checkpoint();
            var before = Pages(db, "$dump").Length;
            db.BeginTrans();
            for (var id = 2; id < 10; id++) db.GetCollection("col").Insert(Doc(id, 20_000));
            Pages(db, "$dump").Length.Should().BeGreaterThan(before + 10);
        }

        [Theory]
        [InlineData("$page_list")]
        [InlineData("$indexes")]
        public void A_collection_that_is_dropped_meanwhile_is_left_out(string view)
        {
            using var db = new LiteDatabase(":memory:");
            foreach (var name in new[] { "a", "b", "c" }) db.GetCollection(name).Insert(Doc(1, 100));
            using (var reader = db.Execute("SELECT $ FROM " + view))
            {
                reader.Read().Should().BeTrue();
                OnOtherThread(() =>
                {
                    foreach (var name in new[] { "a", "b", "c" }) Record.Exception(() => db.DropCollection(name));
                    return null;
                });
                while (reader.Read()) { }
            }
            db.GetCollection("d").Insert(Doc(1, 100));
        }
    }
}
