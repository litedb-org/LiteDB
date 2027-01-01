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
    /// Each rule that the reader follows for collections, extend pages and page contents, with a file that needs it
    /// </summary>
    public class Issue2826_Rules_Tests
    {
        private const uint Nowhere = 1_000_000u;
        private static int IndexOffset(string collection) => 25 + 4 + collection.Length + 8 + 4 + 4 + 3 + 1;
        private static BsonDocument[] Docs(string from, int first, int count, int size = 0) => Enumerable.Range(first, count)
            .Select(i => new BsonDocument { ["_id"] = i, ["from"] = from, ["data"] = new byte[size] }).ToArray();

        [Fact]
        public void Journal_with_only_the_header_is_refused()
        {
            var builder = new V7Builder();
            builder.Add("rows", Docs("rows", 1, 3));
            builder.Build();
            var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "litedb-2826-" + Guid.NewGuid().ToString("n")));
            try
            {
                File.WriteAllBytes(Path.Combine(dir.FullName, "old.db"), builder.ToArray());
                File.WriteAllBytes(Path.Combine(dir.FullName, "old-journal.db"), builder[0]);
                Action open = () => new LiteDatabase(new ConnectionString { Filename = Path.Combine(dir.FullName, "old.db"), Upgrade = true }).Dispose();
                open.Should().Throw<LiteException>().Which.Message.Should().Contain("journal file");
            }
            finally
            {
                dir.Delete(true);
            }
        }

        /// <summary>
        /// v3 writes 8 reserved bytes as zero into the header of each page, and never counts more than the page has room for. A file
        /// that only starts with a possible page id and type is none of its journals.
        /// </summary>
        [Theory]
        [InlineData("reserved bytes", false)]
        [InlineData("free bytes", false)]
        [InlineData("items", false)]
        [InlineData("header type", false)]
        [InlineData("nothing", true)]
        [InlineData("first page", true)]
        public void File_with_the_name_of_a_journal_is_one_only_with_the_page_headers_of_v3(string wrong, bool refused)
        {
            var builder = new V7Builder();
            builder.Add("rows", Docs("rows", 1, 3));
            builder.Build();
            var journal = builder[2].Concat(builder[3]).ToArray();
            for (var page = 0; page < journal.Length; page += V7Image.PageSize)
            {
                if (wrong == "reserved bytes") journal[page + 24] = 1;
                if (wrong == "free bytes") BitConverter.GetBytes((ushort)4072).CopyTo(journal, page + 15);
                if (wrong == "items") BitConverter.GetBytes((ushort)4072).CopyTo(journal, page + 13);
                if (wrong == "header type") journal[page + 4] = 1;
            }
            // a damaged copy does not hide the next one
            if (wrong == "first page") for (var i = 0; i < V7Image.PageSize; i++) journal[i] = 0xAA;

            var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "litedb-2826-" + Guid.NewGuid().ToString("n")));
            try
            {
                var path = Path.Combine(dir.FullName, "old.db");
                var other = Path.Combine(dir.FullName, "old-journal.db");
                File.WriteAllBytes(path, builder.ToArray());
                File.WriteAllBytes(other, journal);
                int Upgrade()
                {
                    using var db = new LiteDatabase(new ConnectionString { Filename = path, Upgrade = true });
                    return db.GetCollection("rows").Count();
                }

                if (refused) ((Func<int>)Upgrade).Should().Throw<LiteException>().Which.Message.Should().Contain("journal file");
                else Upgrade().Should().Be(3);
                File.ReadAllBytes(other).Should().Equal(journal);
            }
            finally
            {
                dir.Delete(true);
            }
        }

        [Theory]
        [InlineData("header")]
        [InlineData("index list")]
        public void Broken_link_does_not_lead_into_a_collection_that_is_lost(string damage)
        {
            var builder = new V7Builder();
            var first = builder.Add("first", Docs("first", 1, 3));
            var second = builder.Add("second", Docs("second", 11, 3));
            builder.Build().Set(first[2].NodePage, first[2].LinkOffset + 12, second[0].NodePage);
            var page = builder.CollectionPage(1);
            if (damage == "header") { builder.Set(0, 102 + 4 + 5 + 4, Nowhere); Array.Clear(builder[page], 0, V7Image.PageSize); }
            else builder.Set(page, IndexOffset("second") - 8, Nowhere);
            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());
            result.Ids("first").Should().Equal(1, 2, 3);
        }

        [Fact]
        public void Two_header_entries_with_one_name_read_it_once()
        {
            var builder = new V7Builder();
            builder.Add("a1", Docs("a1", 1, 3));
            builder.Add("a2", Docs("a2", 1, 5));
            var header = builder.Build()[0];
            header[102 + 10 + 4 + 1] = (byte)'1';
            builder.Set(0, 102 + 10 + 4 + 2, Nowhere);
            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());
            result["a1"].Should().HaveCount(3);
            result["a2"].Should().HaveCount(5);
        }

        // two collections a1 (ids 1-3) and a2 (ids 11-15); header entry n has its name at Name(n) and its page at Link(n)
        private static int Name(int n) => 106 + n * 10;
        private static int Link(int n) => 108 + n * 10;
        private static V7Builder Two(out List<V7Builder.Entry> first, out List<V7Builder.Entry> second)
        {
            var builder = new V7Builder();
            first = builder.Add("a1", Docs("a1", 1, 3));
            second = builder.Add("a2", Docs("a2", 11, 5));
            return builder.Build();
        }
        private static void AssertBoth(V7Builder builder, string first = "a1", string second = "a2")
        {
            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());
            result.Keys.Should().BeEquivalentTo(first, second, Issue2826_Fixture.Errors);
            result.Ids(first).Should().Equal(1, 2, 3);
            result.Ids(second).Should().Equal(11, 12, 13, 14, 15);
            result.Messages().Should().NotBeEmpty();
        }

        [Fact]
        public void Renamed_collection_is_not_found_again()
        {
            var b = Two(out _, out _);
            b[0][Name(0) + 1] = (byte)'3';
            b.Set(0, Link(1), Nowhere);
            AssertBoth(b, "a3");
        }

        [Fact]
        public void Lost_link_and_damaged_name_on_the_page_do_not_end_the_upgrade()
        {
            var b = Two(out _, out _);
            b.Set(0, Link(1), Nowhere);
            b[3][25 + 4] = 1;
            Issue2826_Fixture.UpgradeAny(b.ToArray()).Ids("a1").Should().Equal(1, 2, 3);
        }

        [Fact]
        public void Found_page_does_not_replace_a_collection()
        {
            var b = Two(out _, out _);
            b.Set(0, Link(1), Nowhere);
            b[3][25 + 4 + 1] = (byte)'1';
            Issue2826_Fixture.UpgradeAny(b.ToArray()).Ids("a1").Should().Equal(1, 2, 3);
        }

        [Fact]
        public void Entry_with_damaged_name_and_link_does_not_lose_the_collection()
        {
            var b = Two(out _, out _);
            b[0][Name(1) + 1] = (byte)'7';
            b.Set(0, Link(1), Nowhere);
            var r = Issue2826_Fixture.UpgradeAny(b.ToArray());
            r.Ids("a2").Should().Equal(11, 12, 13, 14, 15);
        }

        [Fact]
        public void Two_entries_lead_to_a_page_with_another_name()
        {
            var b = Two(out _, out _);
            b.Set(0, Link(1), 2u);
            b[2][25 + 4] = (byte)'b';
            var r = Issue2826_Fixture.UpgradeAny(b.ToArray());
            r.Ids("b1").Should().Equal(1, 2, 3);
            r.Ids("a2").Should().Equal(11, 12, 13, 14, 15);
        }

        [Fact]
        public void Exchanged_links_do_not_exchange_the_collections()
        {
            var b = Two(out _, out _);
            b.Set(0, Link(0), 3u);
            b.Set(0, Link(1), 2u);
            AssertBoth(b);
        }

        [Fact]
        public void Two_damaged_names_do_not_end_the_upgrade()
        {
            var b = Two(out _, out _);
            b[0][Name(1)] = 1;
            b[3][25 + 4] = 2;
            Issue2826_Fixture.UpgradeAny(b.ToArray()).Ids("a1").Should().Equal(1, 2, 3);
        }

        [Theory]
        [InlineData("page")]
        [InlineData("header")]
        public void Document_that_can_belong_to_a_lost_collection_is_reported(string damage)
        {
            var builder = new V7Builder();
            var first = builder.Add("a1", Docs("a1", 1, 1));
            var second = builder.Add("a2", Docs("a2", 1, 1));
            builder.Build().Relink(first[0], second[0]);
            Array.Clear(builder[3], 0, V7Image.PageSize);
            if (damage == "header") builder.Set(0, Name(1) - 4, Nowhere);
            // nothing can tell that the document of a2 is the wrong one, but the report must say that it is doubtful
            Array.Clear(builder[first[0].Page], 0, V7Image.PageSize);
            Issue2826_Fixture.UpgradeAny(builder.ToArray()).Messages().Should().Contain(x => x.Contains("nothing but their own index entry confirms it"));
        }

        [Fact]
        public void Damaged_page_of_a_lost_collection_is_reported()
        {
            var b = Two(out _, out var second);
            Array.Clear(b[3], 0, V7Image.PageSize);
            foreach (var x in new[] { 1, 3 }) b.Set(second[x].Page, second[x].BlockOffset + 6, (ushort)1);
            Issue2826_Fixture.UpgradeAny(b.ToArray()).Messages().Should().Contain(x => x.StartsWith($"Data page {second[0].Page} is damaged behind document "));
        }

        [Theory]
        [InlineData("none")]
        [InlineData("null")]
        [InlineData("max")]
        public void Document_without_a_usable_id_is_reported(string id)
        {
            var doc = new BsonDocument { ["from"] = "rows" };
            if (id != "none") doc = new BsonDocument { ["_id"] = id == "null" ? BsonValue.Null : BsonValue.MaxValue, ["from"] = "rows" };
            var b = new V7Builder();
            b.Add("rows", new V7Builder.Entry { Key = 1, Document = BsonSerializer.Serialize(new BsonDocument { ["_id"] = 1 }) }, new V7Builder.Entry { Key = 2, Document = BsonSerializer.Serialize(doc) });
            var r = Issue2826_Fixture.UpgradeAny(b.Build().ToArray());
            r.Ids("rows").Should().Equal(1);
            r.Messages().Should().Contain(x => x.Contains("(_id 2)") && x.Contains("its _id has type"));
        }

        private sealed class OnceFailingStream : MemoryStream
        {
            private readonly long _position;
            private bool _failed;
            public OnceFailingStream(byte[] bytes, long position) : base(bytes) { _position = position; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (this.Position == _position && !_failed)
                {
                    _failed = true;
                    throw new IOException();
                }
                return base.Read(buffer, offset, count);
            }
        }

        [Fact]
        public void One_failed_read_is_not_taken_for_damage()
        {
            var b = new V7Builder();
            var rows = b.Add("rows", Docs("rows", 1, 3, 9000));
            b.Build();
            using (var stream = new OnceFailingStream(b.ToArray(), rows[1].Extend * (long)V7Image.PageSize))
            using (var reader = new FileReaderV7(new EngineSettings { DataStream = stream }, new List<FileReaderError>()))
            {
                reader.Open();
                Action read = () => { foreach (var name in reader.GetCollections()) reader.GetDocuments(name).Count(); };
                read.Should().Throw<IOException>();
            }
        }

        /// <summary>The page is read for the first time while the entries of an index page are parsed</summary>
        [Fact]
        public void Failed_read_behind_a_damaged_link_is_not_taken_for_damage()
        {
            var b = new V7Builder();
            var rows = b.Add("rows", Docs("rows", 1, 3, 2500));
            b.Build();
            b.Set(rows[1].NodePage, rows[1].LinkOffset, rows[1].Page | 0x100000);
            using (var stream = new OnceFailingStream(b.ToArray(), rows[1].Page * (long)V7Image.PageSize))
            using (var reader = new FileReaderV7(new EngineSettings { DataStream = stream }, new List<FileReaderError>()))
            {
                Action read = () =>
                {
                    reader.Open();
                    foreach (var name in reader.GetCollections()) reader.GetDocuments(name).Count();
                };
                read.Should().Throw<IOException>();
            }
        }

        private static readonly int OnePage = 4068 - BsonSerializer.Serialize(Docs("a1", 1, 1)[0]).Length;
        [Fact]
        public void Extend_page_that_was_written_to_a_wrong_place_is_not_used()
        {
            // one extend page each
            var b = new V7Builder();
            var first = b.Add("a1", Docs("a1", 1, 3, OnePage));
            var second = b.Add("a2", Docs("a2", 11, 3, OnePage));
            b.Build();
            first[1].Extend.Should().Be(first[0].Extend + 1);
            b[second[1].Extend].CopyTo(b[first[1].Extend], 0);
            b.Set(first[1].NodePage, first[1].LinkOffset, Nowhere);
            var r = Issue2826_Fixture.UpgradeAny(b.ToArray());
            r["a1"].Should().OnlyContain(x => x["from"] == "a1");
            r["a1"].Should().HaveCount(2);
            r.Ids("a2").Should().Equal(11, 12, 13);
        }

        [Fact]
        public void Short_page_does_not_shift_the_content()
        {
            var b = new V7Builder();
            var rows = b.Add("rows", new BsonDocument { ["_id"] = 1, ["data"] = Enumerable.Repeat((byte)7, 9000).ToArray() });
            b.Build();
            var page = rows[0].Extend;
            b.Set(page, V7Image.ItemCount, (ushort)4000);
            b.Set(page + 2, V7Image.ItemCount, (ushort)(BitConverter.ToUInt16(b[page + 2], V7Image.ItemCount) + 71));
            var r = Issue2826_Fixture.UpgradeAny(b.ToArray());
            r["rows"].Should().ContainSingle().Which["data"].AsBinary.Should().Equal(Enumerable.Repeat((byte)7, 9000));
            r.Messages().Should().HaveCount(2).And.OnlyContain(x => x.Contains(" bytes") && x.Contains(" was read, but its extend page "));
        }

        private static BsonDocument[] Filled(int first, int count) => Enumerable.Range(first, count)
            .Select(i => new BsonDocument { ["_id"] = i, ["data"] = Enumerable.Repeat((byte)i, 9000).ToArray() }).ToArray();
        private static bool Own(BsonDocument d) => d["data"].AsBinary.All(x => x == (byte)d["_id"].AsInt32);

        [Fact]
        public void Two_documents_do_not_share_an_extend_page()
        {
            var b = new V7Builder();
            var rows = b.Add("rows", Filled(1, 3));
            b.Build();
            b.Set(rows[0].Extend, V7Image.NextPage, rows[1].Extend + 1);
            b.Set(rows[1].Extend + 1, V7Image.PrevPage, 2u);
            // the right page of document 1 is lost
            Array.Clear(b[rows[0].Extend + 1], 0, V7Image.PageSize);
            var r = Issue2826_Fixture.UpgradeAny(b.ToArray());
            // two pages lead to the second page of document 2, and nothing tells which one is right
            r["rows"].Should().OnlyContain(x => Own(x)).And.HaveCount(1);
            foreach (var id in new[] { 1, 2 }) r.Messages().Should().Contain(x => x.Contains($"(_id {id})"));
        }

        [Theory]
        [InlineData("type 1")]
        [InlineData("type 9")]
        [InlineData("next nowhere")]
        public void Page_behind_a_damaged_page_is_not_used(string damage)
        {
            var b = new V7Builder();
            var rows = b.Add("rows", Filled(1, 3));
            b.Build();
            b.Set(rows[0].Extend, V7Image.NextPage, rows[1].Extend + 1);
            Array.Clear(b[rows[0].Extend + 1], 0, V7Image.PageSize);
            if (damage == "next nowhere") b.Set(rows[1].Extend, V7Image.NextPage, Nowhere);
            else b[rows[1].Extend][4] = (byte)(damage == "type 1" ? 1 : 9);
            Issue2826_Fixture.UpgradeAny(b.ToArray())["rows"].Should().OnlyContain(x => Own(x)).And.HaveCount(damage == "next nowhere" ? 1 : 2);
        }

        [Fact]
        public void Back_link_to_the_last_page_of_another_document_loses_nothing()
        {
            var b = new V7Builder();
            var rows = b.Add("rows", Filled(1, 3));
            b.Build();
            b.Set(rows[0].Extend + 1, V7Image.PrevPage, rows[1].Extend + 2);
            Issue2826_Fixture.UpgradeAny(b.ToArray())["rows"].Should().OnlyContain(x => Own(x)).And.HaveCount(3);
        }

        [Theory]
        [InlineData("zeroed")]
        [InlineData("cut")]
        [InlineData("count")]
        [InlineData("type")]
        public void Document_whose_own_block_is_lost_does_not_move(string damage)
        {
            var b = new V7Builder();
            var first = b.Add("a1", Docs("a1", 1, 3, 9000));
            var second = b.Add("a2", Docs("a2", 11, 3, 9000));
            b.Build().Set(first[1].Page, first[1].BlockOffset + 2, second[2].Extend);
            var page = second[2].Page;
            var bytes = b.ToArray();
            if (damage == "zeroed") Array.Clear(b[page], 0, V7Image.PageSize);
            if (damage == "count") b.Set(page, V7Image.ItemCount, (ushort)2);
            if (damage == "type") b[page][4] = 9;
            bytes = b.ToArray();
            if (damage == "cut") bytes = bytes.Take((int)page * V7Image.PageSize).ToArray();
            var result = Issue2826_Fixture.UpgradeAny(bytes);
            result["a1"].Should().OnlyContain(x => x["from"] == "a1");
            // these two are repaired, and then only one document has no data block
            result.Ids("a1").Should().Equal(damage == "count" || damage == "type" ? new[] { 1, 2, 3 } : new[] { 1, 3 });
        }
    }
}
