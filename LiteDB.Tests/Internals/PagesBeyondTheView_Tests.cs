using System;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// The data file can have room beyond its last page. A transaction that is still open has reserved pages there,
    /// and the live header names them already. For other readers they do not exist.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class PagesBeyondTheView_Tests
    {
        [Theory]
        [InlineData("SELECT $ FROM $dump")]
        [InlineData("SELECT $ FROM $dump(20)")]
        [InlineData("SELECT $ FROM $page_list")]
        [InlineData("SELECT $ FROM $page_list(20)")]
        public void A_page_that_an_open_transaction_has_reserved_is_not_read(string query)
        {
            using var file = new TempFile();
            var text = "filename=" + file.Filename + ";initial size=2MB";
            using (var db = new LiteDatabase(text))
            {
                BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["text"] = new string('x', 3000) };
                db.GetCollection("rows").Insert(Row(1));
                db.Checkpoint();

                Exception write = null;
                using var ready = new ManualResetEventSlim();
                using var go = new ManualResetEventSlim();
                var writer = new Thread(() => write = Record.Exception(() =>
                {
                    db.BeginTrans();
                    try { for (var i = 2; i <= 100; i++) db.GetCollection("rows").Insert(Row(i)); }
                    finally { ready.Set(); }
                    go.Wait();
                    db.Commit();
                }));
                writer.Start();
                ready.Wait();
                var pages = 0;
                var read = Record.Exception(() => { using var reader = db.Execute(query); while (reader.Read()) pages++; });
                go.Set();
                writer.Join();

                read.Should().BeNull();
                pages.Should().BeLessThan(20);
                write.Should().BeNull();
                if (query.EndsWith("$dump")) db.Execute(query).ToEnumerable().Count().Should().BeGreaterThan(40);
            }
            using var again = new LiteDatabase(text);
            again.GetCollection("rows").Count().Should().Be(100);
        }
    }
}
