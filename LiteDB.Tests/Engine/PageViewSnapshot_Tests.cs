using System;
using System.Linq;
using System.Threading;
using FluentAssertions;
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
                else seen.Should().Contain(before);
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
    }
}
