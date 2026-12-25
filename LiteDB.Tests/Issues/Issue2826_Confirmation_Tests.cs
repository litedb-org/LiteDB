using System;
using System.IO;
using System.Linq;
using System.Text;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Damage that could move a document into another place. The upgrade uses what two places of the file confirm,
    /// and one damaged value alone does not lose a document that it can still read.
    /// </summary>
    public class Issue2826_Confirmation_Tests
    {
        private const string Rows = "integers";
        private const int Large = 9 * 13;

        [Theory]
        [InlineData("collection")]
        [InlineData("index")]
        [InlineData("data")]
        [InlineData("first extend")]
        [InlineData("extend")]
        public void Wrong_page_id_loses_nothing(string type)
        {
            var image = new V7Image(false);
            var block = image.Documents(Rows)[Large];
            var chain = image.ExtendChain(block);
            var page =
                type == "collection" ? image.CollectionPage(Rows) :
                type == "index" ? image.Chain(image.Indexes(Rows)[0])[100].Page :
                type == "data" ? block.Page :
                type == "extend" ? chain[2] : chain[0];
            image.Set(page, 0, 77u);

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().BeEmpty();
            result.Errors.Should().ContainSingle().Which.Should().StartWith($"Page {page} names itself 77.");
        }

        [Fact]
        public void Page_that_was_written_to_a_wrong_place_is_not_used()
        {
            var image = new V7Image(false);
            var blocks = image.Documents(Rows);
            var other = image.Documents("strings")[Large];
            var page = blocks[Large].Page;
            var lost = blocks.Where(x => x.Value.Page == page).Select(x => x.Key).OrderBy(x => x).ToList();
            image[other.Page].CopyTo(image[page], 0);

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().Equal(lost.Select(x => Rows + "/" + x));
            foreach (var id in lost) result.Errors.Should().Contain(x => x.Contains($"(_id {id})"));
        }

        [Fact]
        public void Two_blocks_with_the_same_index_lose_nothing()
        {
            var image = new V7Image(false);
            var page = image.Documents(Rows).Values.GroupBy(x => x.Page).First(x => x.Count() > 2);
            var blocks = page.ToList();
            image.Set(page.Key, blocks[0].ExtendOffset - 2, blocks[1].Index);

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().BeEmpty();
            result.Errors.Should().ContainSingle().Which.Should().Contain("(_id 0) was read at");
        }

        [Fact]
        public void Entry_with_a_wrong_index_in_the_right_page_loses_nothing()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Documents("rows", 10));
            builder.Build().Relink(rows[2], rows[6]);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(Enumerable.Range(1, 10));
            result.Messages().Should().ContainSingle().Which.Should().Contain("(_id 3) was read at 3:2 (number 3 of the page)");
        }

        [Fact]
        public void Entry_that_leads_to_the_same_id_in_another_collection_does_not_copy_it()
        {
            var builder = new V7Builder();
            var first = builder.Add("first", Documents("first", 10));
            var second = builder.Add("second", Documents("second", 10));
            builder.Build().Relink(first[4], second[4]);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("first").Should().Equal(Enumerable.Range(1, 10));
            result["first"].Should().OnlyContain(x => x["from"] == "first");
            result.Ids("second").Should().Equal(Enumerable.Range(1, 10));
            result.Messages().Should().ContainSingle().Which.Should().Contain($"(_id 5) was read at {first[4].Address}").And.Contain("a document of another collection");
            result[Issue2826_Fixture.Errors][0]["collection"].AsString.Should().Be("first");
        }

        [Fact]
        public void Documents_with_the_same_extend_page_are_reported()
        {
            var builder = new V7Builder();
            var first = builder.Add("first", Documents("first", 3, 9000));
            var second = builder.Add("second", Documents("second", 3, 9000));
            builder.Build().Set(first[1].Page, first[1].BlockOffset + 2, second[1].Extend);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Messages().Should().ContainSingle().Which.Should()
                .Contain($"The documents at {first[1].Address} and {second[1].Address} (_id 2) have the same extend page");
        }

        [Fact]
        public void Damaged_key_does_not_lose_its_document()
        {
            var image = new V7Image(false);
            var node = image.Chain(image.Indexes(Rows)[0])[7];
            image.Set(node.Page, node.DataBlockOffset - 4, 123456u);

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().BeEmpty();
            result.Errors.Should().ContainSingle().Which.Should().Contain("(_id 123456) has _id 7: one of them is damaged");
        }

        [Theory]
        [InlineData("other head, other index")]
        [InlineData("lost collection")]
        public void Two_damaged_links_do_not_move_a_collection(string damage)
        {
            var image = new V7Image(false);
            var foreign = damage == "lost collection" ? "strings" : "guids";
            image.Set(image.CollectionPage(Rows), image.Indexes(Rows)[0].HeadOffset, image.Indexes(foreign)[0].HeadPage);

            if (damage == "lost collection") Array.Clear(image[image.CollectionPage(foreign)], 0, V7Image.PageSize);
            else image.Set(image.CollectionPage(foreign), image.Indexes(foreign)[0].HeadOffset, 1_000_000u);

            // the fixture fails if a document arrives in a wrong collection
            var result = Issue2826_Fixture.Upgrade(image);

            // the tail of each index still leads to all of its pages
            if (damage == "lost collection") result.Lost.Should().OnlyContain(x => x.StartsWith(foreign) || x.StartsWith(Rows)).And.HaveCountGreaterOrEqualTo(Corpus.Count);
            else result.Lost.Should().BeEmpty();
            foreach (var lost in result.Lost.Select(x => x.Split('/')))
            {
                var block = new V7Image(false).Documents(lost[0])[int.Parse(lost[1])];
                result.Errors.Should().Contain(x => x.Contains($" {block.Address} "));
            }
        }

        [Fact]
        public void Broken_link_into_a_lost_collection_does_not_move_its_documents()
        {
            var image = new V7Image(false);
            var node = image.Chain(image.Indexes(Rows)[0])[100];
            image.Set(node.Page, node.NextOffset(), image.Chain(image.Indexes("strings")[0])[50].Page);
            Array.Clear(image[image.CollectionPage("strings")], 0, V7Image.PageSize);

            var result = Issue2826_Fixture.Upgrade(image);

            result.Found["strings"].Should().BeEmpty();
            result.Lost.Should().HaveCountGreaterOrEqualTo(Corpus.Count);
        }

        [Theory]
        [InlineData("header", (byte)'z', "integerz")]
        [InlineData("header", (byte)1, Rows)]
        [InlineData("page", (byte)'z', Rows)]
        public void One_damaged_collection_name_loses_nothing(string place, byte value, string expected)
        {
            var image = new V7Image(false);
            if (place == "header") image[0][image.HeaderEntry(Rows) - 1] = value;
            else image[image.CollectionPage(Rows)][25 + 4 + Rows.Length - 1] = value;

            var result = Issue2826_Fixture.UpgradeAny(image.ToArray());

            result[expected].Should().HaveCount(Corpus.Count);
            result.Should().HaveCount(Corpus.Collections.Length + 1);
            result.Messages().Should().ContainSingle().Which.Should().EndWith($"It was copied as `{expected}`");
        }

        [Fact]
        public void Header_with_the_same_name_twice_keeps_both_collections()
        {
            var builder = new V7Builder();
            builder.Add("a1", Documents("a1", 3));
            builder.Add("a2", Documents("a2", 5));
            var header = builder.Build()[0];
            header[Array.IndexOf(header, (byte)'2')] = (byte)'1';

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["a1"].Should().HaveCount(3);
            result["a2"].Should().HaveCount(5);
            result.Messages().Should().ContainSingle();
        }

        [Theory]
        [InlineData("index")]
        [InlineData("data")]
        public void Lowered_item_count_is_reported(string type)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Documents("rows", 10));
            var page = builder.Build()[type == "index" ? rows[0].NodePage : rows[0].Page];
            page[V7Image.ItemCount] = 5;

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            var copied = result["rows"].Count;
            copied.Should().Be(type == "index" ? 10 : 5);
            if (copied < 10) result.Messages().Should().Contain($"v4 counted 10 documents in collection `rows`, and {copied} were read");
            result.Messages().Should().Contain(x => x.Contains("there is more content than its header counts"));
            foreach (var row in rows.Skip(copied))
                result.Messages().Should().Contain(x => x.Contains($"(_id {row.Key})") || x.Contains($"Data page {row.Page} is damaged"));
        }

        [Fact]
        public void Too_low_last_page_is_reported_and_loses_nothing()
        {
            var image = new V7Image(false);
            var last = (uint)image.PageCount - 1;
            image.Set(0, 25 + 27 + 1 + 2 + 4, 20u);

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().BeEmpty();
            result.Errors.Should().ContainSingle().Which.Should().StartWith("The header names 20 as the last page, but the pages up to ");
        }

        [Fact]
        public void Page_with_an_unknown_type_is_reported()
        {
            var image = new V7Image(false);
            var page = image.Documents(Rows)[Large].Extend;
            image[page][4] = 9;

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().Equal(Rows + "/" + Large);
            result.Errors.Should().Contain($"Page {page} cannot be read: it has the unknown type 9");
        }

        [Fact]
        public void Document_found_through_another_index_is_not_reported_as_lost()
        {
            var image = new V7Image(false);
            var node = image.Chain(image.Indexes(Rows)[0])[7];
            image.Set(node.Page, node.DataBlockOffset, 1_000_000u);
            // two entries with this key: only another index can tell that the document is the right one
            image.Set(node.Page, node.DataBlockOffset - 4, 8u);
            image.Set(image.Chain(image.Indexes(Rows)[0])[8].Page, image.Chain(image.Indexes(Rows)[0])[8].DataBlockOffset, 1_000_000u);

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().BeEmpty();
            result.Errors.Should().Contain(x => x.Contains("(_id 8) was read through another index"));
        }

        [Fact]
        public void Cut_off_file_reports_how_many_documents_are_missing()
        {
            var builder = new V7Builder();
            var kept = builder.Add("kept", Documents("kept", 20));
            var rows = builder.Add("rows", Documents("rows", 300, 100));
            var bytes = builder.Build().ToArray();
            // the index of the second collection is at the end, so all of its data pages are there
            var half = bytes.Take((int)rows[200].Page * V7Image.PageSize).ToArray();

            var result = Issue2826_Fixture.UpgradeAny(half);

            result["kept"].Should().HaveCount(20);
            result["rows"].Should().BeEmpty();
            var messages = result.Messages();
            messages.Should().Contain($"The file is truncated: it has {half.Length / V7Image.PageSize} of {bytes.Length / V7Image.PageSize} pages")
                .And.Contain("v4 counted 300 documents in collection `rows`, and 0 were read");
            foreach (var row in rows.Where(x => x.Page < rows[200].Page)) messages.Should().Contain(x => x.Contains($" {row.Address} (_id {row.Key})"));
        }

        internal static BsonDocument[] Documents(string from, int count, int size = 0) => Enumerable.Range(1, count)
            .Select(i => new BsonDocument { ["_id"] = i, ["from"] = from, ["data"] = new byte[size] }).ToArray();
    }
}
