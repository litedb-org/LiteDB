using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Pages whose first bytes are lost, and parts of a page that belong to another one
    /// </summary>
    public class Issue2826_Starts_Tests
    {
        private const string Rows = "integers";

        private static BsonDocument[] Docs(string from, int first, int count, int size = 10) =>
            Enumerable.Range(first, count).Select(i => new BsonDocument { ["_id"] = i, ["from"] = from, ["data"] = new byte[size] }).ToArray();

        private static void Garble(byte[] page, int block) => new Random(block).NextBytes(page.AsSpan(block * 16, 16));

        /// <summary>
        /// In an encrypted file, one changed bit makes a block of 16 bytes unreadable and changes one bit of the next one
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Sixteen_lost_bytes_of_a_collection_page_lose_nothing(bool encrypted)
        {
            for (var block = 0; block < 13; block++)
            {
                var image = new V7Image(encrypted);
                var page = image[image.CollectionPage(Rows)];

                if (encrypted) Garble(page, block);
                else Array.Clear(page, block * 16, 16);

                // the length of the name
                if (encrypted && block == 0) page[25] ^= 1;

                var result = Issue2826_Fixture.Upgrade(image);

                result.Lost.Should().BeEmpty("block {0} is not needed", block);
                result.Errors.Should().NotBeEmpty();
            }
        }

        [Fact]
        public void Index_page_without_its_header_loses_nothing()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs("rows", 1, 300));
            builder.Build();
            var page = rows[150].NodePage;
            Garble(builder[page], 0);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().BeEquivalentTo(Enumerable.Range(1, 300));
            result.Messages().Should().Equal($"Page {page} was repaired: its start is lost");
        }

        /// <summary>
        /// The number of the page before it is damaged, and an empty page has that number
        /// </summary>
        [Fact]
        public void Back_link_to_an_empty_page_does_not_lose_the_document()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs("rows", 1, 3, 15000));
            builder.Build();
            var bytes = builder.ToArray();
            var last = (uint)(bytes.Length / V7Image.PageSize);
            var empty = new byte[V7Image.PageSize];
            BitConverter.GetBytes(last).CopyTo(empty, 0);
            BitConverter.GetBytes(V7Image.None).CopyTo(empty, V7Image.PrevPage);
            BitConverter.GetBytes(V7Image.None).CopyTo(empty, V7Image.NextPage);
            bytes = bytes.Concat(empty).ToArray();
            BitConverter.GetBytes(last).CopyTo(bytes, 59);
            BitConverter.GetBytes(last).CopyTo(bytes, (int)(rows[1].Extend + 1) * V7Image.PageSize + V7Image.PrevPage);

            var result = Issue2826_Fixture.UpgradeAny(bytes);

            result.Ids("rows").Should().Equal(1, 2, 3);
            result.Messages().Should().ContainSingle().Which.Should().Contain($"has a wrong back link to page {last}");
        }

        /// <summary>
        /// v4 does not update the length of a key if a program changed the document that is the key in place
        /// </summary>
        [Fact]
        public void Document_key_with_an_old_length_is_no_damage()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", new[] { "new", "finished", "other" }.Select((x, i) => new BsonDocument { ["_id"] = new BsonDocument { ["state"] = x, ["n"] = i } }).ToArray());
            builder.Build();
            var length = BsonSerializer.Serialize(rows[1].Key.AsDocument).Length;
            builder.Set(rows[1].NodePage, rows[1].LinkOffset - length - 3, (ushort)(length - 5));

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["rows"].Select(x => x["_id"]["state"].AsString).Should().BeEquivalentTo("new", "finished", "other");
            result.Messages().Should().BeEmpty();
        }

        [Fact]
        public void Document_of_another_page_behind_the_last_one_is_not_added()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs("rows", 1, 10, 100));
            var others = builder.Add("others", Docs("others", 101, 20, 100));
            builder.Build();
            var other = others[15];
            other.Page.Should().Be(others[0].Page);
            Buffer.BlockCopy(builder[other.Page], other.BlockOffset, builder[rows[0].Page], other.BlockOffset, others[16].BlockOffset - other.BlockOffset);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().BeEquivalentTo(Enumerable.Range(1, 10));
            result.Ids("others").Should().BeEquivalentTo(Enumerable.Range(101, 20));
            result.Messages().Should().Contain(x => x.Contains("were not copied") && x.Contains("(_id 116)"));
        }

        [Fact]
        public void Changed_bytes_behind_the_last_document_are_not_taken_for_a_document()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs("rows", 1, 3));
            var large = builder.Add("large", Docs("large", 1, 1, 15000));
            builder.Build();
            builder.Set(rows[0].Page, 3000, large[0].Extend);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().BeEquivalentTo(new[] { 1, 2, 3 });
            result.Ids("large").Should().Equal(1);
            result.Messages().Should().ContainSingle().Which.Should().EndWith("there is more content than its header counts");
        }

        /// <summary>
        /// Entries of another index were written over a part of an index page. As many entries of both lead to the documents, but
        /// only the right ones are linked.
        /// </summary>
        [Fact]
        public void Entries_from_another_index_page_do_not_copy_documents()
        {
            var builder = new V7Builder();
            var one = builder.Add("one", Docs("one", 1, 5));
            var two = builder.Add("two", Docs("two", 1001, 200));
            builder.Build();
            var size = one[1].LinkOffset - one[0].LinkOffset;
            Buffer.BlockCopy(builder[one[0].NodePage], one[0].LinkOffset + 18 - size, builder[two[0].NodePage], two[0].LinkOffset + 18 - size, 5 * size);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("one").Should().BeEquivalentTo(Enumerable.Range(1, 5));
            result["two"].Select(x => x["from"].AsString).Should().OnlyContain(x => x == "two");
            result.Messages().Should().Contain(x => x.Contains("another one that has right links leads to the same document"));
        }
    }
}
