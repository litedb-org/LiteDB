#if DEBUG || TESTING
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// The pages of a commit reach the WAL snapshot by snapshot, the collection page after the other pages
    /// of its snapshot and the header last, and only the last page confirms the transaction. When a write
    /// fails, the disk layer owns the buffers up to the failed page and the snapshots keep the others.
    /// </summary>
    public class TransactionPersistOrder_Tests
    {
        private static BsonDocument Doc(int id, int size = 400) => new BsonDocument { ["_id"] = id, ["k"] = id % 7, ["p"] = new string('p', size) };

        private static LiteEngine Open(Stream data, Stream log) => new LiteEngine(new EngineSettings
        {
            DataStream = data, LogStream = log, CompactStorage = CompactStorageMode.Legacy, TransactionPageLimit = 1000
        });

        private static void Seed(LiteEngine engine, int collections)
        {
            engine.Pragma("CHECKPOINT", 0);
            for (var c = 0; c < collections; c++)
            {
                engine.Insert("col" + c, Enumerable.Range(1, 40).Select(i => Doc(i)), BsonAutoId.Int32);
                engine.EnsureIndex("col" + c, "k", "$.k", false);
            }
        }

        // The dirty pages as the snapshots hold them, by the definition and not by the code under test.
        private static List<uint> ExpectedPages(TransactionService transaction)
        {
            var pages = new List<uint>();
            foreach (var snapshot in transaction.Snapshots.Where(x => x.Mode == LockMode.Write))
            {
                pages.AddRange(snapshot.LocalPages.Where(x => x.IsDirty).Select(x => x.PageID));
                if (snapshot.CollectionPage?.IsDirty == true) pages.Add(snapshot.CollectionPage.PageID);
            }
            if (transaction.Pages.HeaderChanged) pages.Add(0);
            return pages;
        }

        [Theory]
        [InlineData(1, false)]
        [InlineData(1, true)]
        [InlineData(3, false)]
        [InlineData(3, true)]
        [InlineData(20, false)]
        [InlineData(20, true)]
        public void A_commit_writes_the_pages_of_its_snapshots_in_order(int collections, bool newPages)
        {
            using var engine = Open(new MemoryStream(), new MemoryStream());
            Seed(engine, collections);
            engine.BeginTrans().Should().BeTrue();
            var transaction = engine.GetMonitor().GetThreadTransaction();
            // Read snapshots between the written ones have no pages to write.
            engine.Query("other", new Query()).Dispose();
            for (var c = collections - 1; c >= 0; c--)
            {
                engine.Update(c % 2 == 0 ? "col" + c : "COL" + c, new[] { Doc(5), Doc(20 + c) }).Should().Be(2);
                if (newPages) engine.Insert("col" + c, new[] { Doc(500, 7000) }, BsonAutoId.Int32);
            }

            var written = new List<(uint Page, bool Confirmed)>();
            var expected = ExpectedPages(transaction);
            transaction.Pages.HeaderChanged.Should().Be(newPages);
            engine.SimulateDiskWriteFail = page => written.Add((page.ReadUInt32(BasePage.P_PAGE_ID), page.ReadBool(BasePage.P_IS_CONFIRMED)));
            engine.Commit().Should().BeTrue();
            engine.SimulateDiskWriteFail = null;

            written.Select(x => x.Page).Should().Equal(expected);
            written.Select(x => x.Confirmed).Should().Equal(expected.Select((_, i) => i == expected.Count - 1));
        }

        [Fact]
        public void Snapshots_are_found_by_name_in_any_case_and_keep_their_order()
        {
            using var engine = Open(new MemoryStream(), new MemoryStream());
            engine.BeginTrans().Should().BeTrue();
            var transaction = engine.GetMonitor().GetThreadTransaction();
            var model = new Dictionary<string, Snapshot>(StringComparer.OrdinalIgnoreCase);
            var random = new Random(7);
            for (var i = 0; i < 400; i++)
            {
                var name = "col" + random.Next(30);
                if (random.Next(2) == 0) name = name.ToUpperInvariant();
                var mode = random.Next(3) == 0 ? LockMode.Write : LockMode.Read;
                var snapshot = transaction.CreateSnapshot(mode, name, false);
                if (model.TryGetValue(name, out var known) && (mode == LockMode.Read || known.Mode == LockMode.Write))
                    snapshot.Should().BeSameAs(known);
                model[name] = snapshot;
                transaction.Snapshots.Count().Should().Be(model.Count);
                transaction.Snapshots.SequenceEqual(model.Values).Should().BeTrue();
            }

            Action change = () => { foreach (var _ in transaction.Snapshots) transaction.CreateSnapshot(LockMode.Read, "added", false); };
            change.Should().Throw<InvalidOperationException>();
            engine.Rollback().Should().BeTrue();
        }

        [Fact]
        public void A_replaced_read_snapshot_of_an_open_cursor_comes_after_the_current_ones()
        {
            using var engine = Open(new MemoryStream(), new MemoryStream());
            Seed(engine, 2);
            engine.BeginTrans().Should().BeTrue();
            var transaction = engine.GetMonitor().GetThreadTransaction();
            using (var reader = engine.Query("col0", new Query()))
            {
                reader.Read().Should().BeTrue();
                var read = transaction.Snapshots.Single();
                engine.Update("col0", new[] { Doc(5) }).Should().Be(1);
                engine.Update("col1", new[] { Doc(5) }).Should().Be(1);
                transaction.Snapshots.SelectPlain(x => (x.CollectionName, x.Mode)).Should().Equal(
                    ("col0", LockMode.Write), ("col1", LockMode.Write), ("col0", LockMode.Read));
                transaction.Snapshots.Last().Should().BeSameAs(read);
                reader.Read().Should().BeTrue();
            }
            engine.Commit().Should().BeTrue();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_failed_write_leaves_the_later_pages_with_their_snapshots(bool newPages)
        {
            var writes = 1;
            for (var fail = 0; fail < writes; fail++)
            {
                var data = new MemoryStream();
                var log = new MemoryStream();
                using (var engine = Open(data, log))
                {
                    Seed(engine, 4);
                    engine.BeginTrans().Should().BeTrue();
                    var transaction = engine.GetMonitor().GetThreadTransaction();
                    for (var c = 0; c < 3; c++)
                    {
                        engine.Update("col" + c, new[] { Doc(5, 900), Doc(33, 10) }).Should().Be(2);
                        if (newPages) engine.Insert("col" + c, new[] { Doc(500, 7000) }, BsonAutoId.Int32);
                    }
                    // A write snapshot whose pages stay clean.
                    engine.Update("col3", new[] { Doc(999) }).Should().Be(0);
                    var expected = ExpectedPages(transaction);
                    writes = expected.Count;
                    var pages = transaction.Snapshots.SelectMany(x => x.LocalPages.Concat(new[] { x.CollectionPage }))
                        .ToDictionary(x => x.PageID);
                    var clean = pages.Values.Where(x => !x.IsDirty).ToArray();
                    clean.Should().NotBeEmpty();

                    var cache = clean[0].Buffer.Cache;
                    var count = 0;
                    engine.SimulateDiskWriteFail = _ => { if (count++ == fail) throw new InvalidOperationException("simulated"); };
                    // Not through the engine, which rolls back at once.
                    Action commit = () => transaction.Commit();
                    commit.Should().Throw<InvalidOperationException>().WithMessage("simulated");
                    engine.SimulateDiskWriteFail = null;
                    count.Should().Be(fail + 1, "nothing is written after the failure");

                    // The page after the failed one was already looked at, but its buffer not taken.
                    for (var i = 0; i < expected.Count; i++)
                    {
                        if (expected[i] != 0) pages[expected[i]].OwnsBuffer.Should().Be(i > fail, $"page {i} of {expected.Count}, failed at {fail}");
                    }
                    clean.Should().OnlyContain(x => x.OwnsBuffer);

                    Action rollback = () => transaction.Rollback();
                    if (newPages)
                    {
                        // Giving new pages back is a write, which the stopped engine refuses; its cache goes with it.
                        rollback.Should().Throw<LiteException>();
                    }
                    else
                    {
                        rollback();
                        cache.WritablePages.Should().Be(0);
                        cache.PinnedPages.Should().Be(0);
                    }
                    // The failed commit stopped the engine, so nothing it left behind can be written.
                    Action update = () => engine.Update("col1", new[] { Doc(6, 1200) });
                    update.Should().Throw<LiteException>();
                }

                using var again = Open(data, log);
                for (var c = 0; c < 3; c++)
                {
                    using var reader = again.Query("col" + c, new Query());
                    var lengths = new List<int>();
                    while (reader.Read()) lengths.Add(reader.Current["p"].AsString.Length);
                    lengths.Should().Equal(Enumerable.Repeat(400, 40));
                }
            }
            writes.Should().BeGreaterOrEqualTo(6);
        }
    }
}
#endif
