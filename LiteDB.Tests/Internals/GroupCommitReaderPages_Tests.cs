#if NET8_0_OR_GREATER
using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Issues;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Internals
{
    /// <summary>
    /// Read-only page views ($dump, $page_list) read pages at the durable prefix while a grouped
    /// commit waits for its barrier. Their page range and list heads must come from that same view,
    /// never from the live header that already names the pending commit's pages.
    /// </summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class GroupCommitReaderPages_Tests
    {
        private static readonly string Payload = new string('x', 40000);

        [Theory]
        [InlineData("$dump", false)]
        [InlineData("$page_list", false)]
        [InlineData("$page_list", true)]
        public async Task Page_views_stay_inside_the_durable_prefix(string view, bool freed)
        {
            using var file = new TempFile();
            int[] durablePages;
            uint[] pending;
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, DurableCommits = true }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var disk = (DiskService)typeof(LiteEngine).GetField("_disk", flags).GetValue(engine);
                var header = (HeaderPage)typeof(LiteEngine).GetField("_header", flags).GetValue(engine);
                disk.CommitGroup.Should().NotBeNull("the scenario needs a grouped device barrier");
                var other = db.GetCollection("other");
                other.Insert(new BsonDocument { ["_id"] = 1, ["value"] = "seed" });
                db.Checkpoint();
                header.FreeEmptyPageList.Should().Be(uint.MaxValue, "A must extend the file, not reuse pages");
                var dataPages = (uint)(disk.GetFileLength(FileOrigin.Data) / PAGE_SIZE);
                durablePages = Dump(db).Select(x => x["pageID"].AsInt32).ToArray();
                durablePages.Should().Equal(Enumerable.Range(0, (int)dataPages));
                var durableLists = Lists(db);

                using var gate = new GroupCommitBarrierGate();
                Task<Exception> a = null, b = null;
                try
                {
                    // A appends pages past the data file's end and parks on its barrier.
                    a = GroupCommitBarrierGate.Run(() => other.Insert(new BsonDocument { ["_id"] = 2, ["payload"] = Payload }));
                    gate.Held();
                    await gate.Confirmed(1);
                    header.LastPageID.Should().BeGreaterOrEqualTo(dataPages, "A's pages exist only in the WAL");
                    pending = Enumerable.Range((int)dataPages, (int)(header.LastPageID - dataPages + 1)).Select(x => (uint)x).ToArray();
                    if (freed)
                    {
                        // B frees A's pages: the live free list now starts past the data file's end.
                        b = GroupCommitBarrierGate.Run(() => other.Delete(2).Should().BeTrue());
                        await gate.Confirmed(2);
                        pending.Should().Contain(header.FreeEmptyPageList);
                    }

                    // Readers see the durable prefix: the same pages and lists as before A.
                    if (view == "$dump")
                    {
                        Dump(db).Select(x => x["pageID"].AsInt32).Should().Equal(durablePages);
                        foreach (var id in pending) Dump(db, id).Should().BeEmpty();
                    }
                    else
                    {
                        Lists(db).Should().Equal(durableLists);
                        foreach (var id in pending) Lists(db, id).Should().BeEmpty();
                    }
                    gate.Barriers.Should().Be(1, "every commit is still pending behind A's barrier");
                }
                finally { await gate.ReleaseAndAwait(a, b); }

                Verify(db, durablePages, pending, freed);
                db.Checkpoint();
                Verify(db, durablePages, pending, freed);
            }

            for (var open = 0; open < 3; open++)
            {
                using var reopened = new LiteDatabase(new ConnectionString { Filename = file.Filename });
                Verify(reopened, durablePages, pending, freed);
                reopened.Checkpoint();
            }
        }

        [Fact]
        public async Task Page_list_takes_the_empty_list_head_from_the_durable_header()
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, DurableCommits = true });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var header = (HeaderPage)typeof(LiteEngine).GetField("_header", flags).GetValue(engine);
            var other = db.GetCollection("other");
            other.Insert(new BsonDocument { ["_id"] = 1, ["value"] = "seed" });
            other.Insert(new BsonDocument { ["_id"] = 2, ["payload"] = Payload });
            db.Checkpoint();
            var durableLists = Lists(db);
            durableLists.Should().NotContain(x => x.Contains(":Empty:"));

            using var gate = new GroupCommitBarrierGate();
            Task<Exception> a = null;
            try
            {
                // A frees checkpointed data pages: the live free list starts at a page
                // that is still a data page in the durable prefix.
                a = GroupCommitBarrierGate.Run(() => other.Delete(2).Should().BeTrue());
                gate.Held();
                await gate.Confirmed(1);
                header.FreeEmptyPageList.Should().NotBe(uint.MaxValue);
                Lists(db).Should().Equal(durableLists);
            }
            finally { await gate.ReleaseAndAwait(a); }

            Lists(db).Where(x => x.Contains(":Empty:")).Should().NotBeEmpty();
            other.FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1);
        }

        private static BsonDocument[] Dump(LiteDatabase db, uint? pageID = null) =>
            db.Execute(pageID == null ? "SELECT $ FROM $dump" : $"SELECT $ FROM $dump({pageID})")
                .ToEnumerable().Select(x => x.AsDocument).ToArray();

        private static string[] Lists(LiteDatabase db, uint? pageID = null) =>
            db.Execute(pageID == null ? "SELECT $ FROM $page_list" : $"SELECT $ FROM $page_list({pageID})")
                .ToEnumerable().Select(x => $"{x["pageID"].AsInt32}:{x["pageType"].AsString}:{Text(x["collection"])}:{Text(x["index"])}").ToArray();

        private static string Text(BsonValue value) => value.IsNull ? "" : value.AsString;

        private static void Verify(LiteDatabase db, int[] durablePages, uint[] pending, bool freed)
        {
            var other = db.GetCollection("other");
            other.FindById(1)["value"].AsString.Should().Be("seed");
            if (freed) other.FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1);
            else
            {
                other.FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 2);
                other.FindById(2)["payload"].AsString.Should().Be(Payload);
            }

            // The committed pages are visible now, in both views.
            var dump = Dump(db);
            dump.Select(x => x["pageID"].AsInt32).Should().Equal(durablePages.Concat(pending.Select(x => (int)x)));
            var expectedType = freed ? "Empty" : "Data";
            foreach (var id in pending) dump[id]["pageType"].AsString.Should().Be(expectedType);
            var empty = Lists(db).Where(x => x.Contains(":Empty:")).Select(x => uint.Parse(x.Split(':')[0])).ToArray();
            if (freed) empty.Should().BeEquivalentTo(pending);
            else empty.Should().BeEmpty();
        }
    }
}
#endif
