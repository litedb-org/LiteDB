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

                if (encrypted) Issue2826_Fixture.Garble(page, block);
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
            Issue2826_Fixture.Garble(builder[page], 0);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().BeEquivalentTo(Enumerable.Range(1, 300));
            result.Messages().Should().Equal($"Page {page} was repaired: its start is lost");
        }

        /// <summary>
        /// An entry has more than 32 bytes, so a lost block damages one or two of them
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Damaged_entries_do_not_hide_the_ones_behind_them(bool isOrdered)
        {
            var builder = new V7Builder { IsOrdered = isOrdered };
            // each document has its own page, so nothing but its entry leads to it
            var rows = builder.Add("rows", Docs("rows", 1, 300, 2500));
            builder.Build();
            var page = rows[150].NodePage;

            for (var block = 5; block < 200; block += 8)
            {
                var bytes = builder.ToArray();
                var damaged = builder[page].ToArray();
                Issue2826_Fixture.Garble(damaged, block);
                damaged.CopyTo(bytes, (int)page * V7Image.PageSize);

                var result = Issue2826_Fixture.UpgradeAny(bytes);

                result.Ids("rows").Distinct().Count().Should().BeGreaterOrEqualTo(298, "block {0} has one or two entries", block);
                result.Messages().Should().NotBeEmpty();
            }
        }

        /// <summary>
        /// A lost sector ends inside the next entry or block, whose index then reads as 0, like that of the first one
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Lost_sector_that_ends_in_an_index_loses_no_item_in_front_of_it(bool isOrdered)
        {
            for (var shift = 0; shift < 4; shift++)
            {
                var builder = new V7Builder { IsOrdered = isOrdered };
                var rows = builder.Add("rows", Docs("rows", 1, 300, 2500));
                builder.Build();
                var entry = rows.Where(x => x.NodePage == rows[0].NodePage).OrderBy(x => x.LinkOffset).ElementAt(40);
                // the entry starts 23 bytes in front of the link: frame of 19 bytes, and a key of 4 bytes
                var end = entry.LinkOffset - 23 + shift;
                Array.Clear(builder[entry.NodePage], end - 512, 512);

                var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

                result.Ids("rows").Distinct().Count().Should().BeGreaterOrEqualTo(300 - 15, "the entries have 41 bytes");
                result.Messages().Should().NotBeEmpty();
            }
        }

        [Fact]
        public void Sixteen_lost_bytes_do_not_hide_the_blocks_behind_them()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs("rows", 1, 20, 5000));
            builder.Build();
            // the end of a block of 8 bytes, the next one, and the index of the one behind it
            Array.Clear(builder[rows[8].Page], rows[8].BlockOffset - 6, 16);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Distinct().Count().Should().BeGreaterOrEqualTo(17);
        }

        /// <summary>
        /// The last block of the other part ends behind the content of the page
        /// </summary>
        [Fact]
        public void Part_of_another_data_page_does_not_hide_the_blocks_behind_it()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs("rows", 1, 20, 100));
            var others = builder.Add("others", Docs("others", 101, 1, 3000));
            builder.Build();
            var from = builder[others[0].Page];
            var end = rows[19].BlockOffset + rows[19].Document.Length + 8;
            // a block that starts in the damaged part and reaches the end of the content
            var start = rows[5].BlockOffset + 3;
            var part = new byte[60];
            Buffer.BlockCopy(from, others[0].BlockOffset, part, 0, part.Length);
            BitConverter.GetBytes((ushort)7).CopyTo(part, 0);
            BitConverter.GetBytes((ushort)(end - start - 8)).CopyTo(part, 6);
            BitConverter.GetBytes(end - start - 8).CopyTo(part, 8);
            part.CopyTo(builder[rows[0].Page], start);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Distinct().Should().Contain(Enumerable.Range(7, 14));
        }

        /// <summary>
        /// A sector of one index page was written over that of another one. The entries of the intact front confirm each other, which
        /// tells nothing about those behind it.
        /// </summary>
        [Theory]
        [InlineData(40, 1536)]
        [InlineData(139, 1024)]
        [InlineData(218, 1024)]
        [InlineData(324, 1536)]
        [InlineData(921, 2560)]
        [InlineData(1112, 2048)]
        public void Sector_of_another_index_page_does_not_hide_the_entries_around_it(int seed, int sector)
        {
            var random = new Random(seed);
            var builder = new V7Builder { IsOrdered = seed % 3 != 0 };
            // keys of different lengths, so the entries of the two pages have different positions
            var keys = Enumerable.Range(1, 120).Select(i => i.ToString("d4") + new string('x', random.Next(seed % 2 == 0 ? 5 : 40))).ToList();
            var rows = builder.Add("rows", keys.Select(x => new BsonDocument { ["_id"] = x, ["data"] = new byte[2500] }).ToArray());
            builder.Build();
            var pages = rows.Select(x => x.NodePage).Distinct().ToList();
            pages.Should().HaveCount(2);
            var to = (int)pages[seed == 139 || seed == 921 ? 1 : 0];
            var from = pages.Single(x => x != to);
            var bytes = builder.ToArray();
            Buffer.BlockCopy(builder[from], sector, bytes, to * V7Image.PageSize + sector, 512);

            var result = Issue2826_Fixture.UpgradeAny(bytes);

            result["rows"].Select(x => x["_id"].AsString).Distinct().Count().Should().BeGreaterOrEqualTo(120 - 13, "the entries have 41 to 80 bytes");
            result.Messages().Should().NotBeEmpty();
        }

        /// <summary>
        /// Only the headers of two extend pages were exchanged, and one page is damaged. Its content is at the right place.
        /// </summary>
        [Fact]
        public void Exchanged_headers_of_extend_pages_do_not_mix_documents()
        {
            var builder = new V7Builder();
            var sizes = new[] { 5000, 7000 };
            var rows = builder.Add("rows", sizes.Select((x, i) => new BsonDocument { ["_id"] = i + 1, ["data"] = Enumerable.Repeat((byte)(i + 1), x).ToArray() }).ToArray());
            builder.Build();
            var pages = rows.Select(x => x.Extend + 1).ToArray();
            var bytes = builder.ToArray();
            for (var i = 0; i < 2; i++) Buffer.BlockCopy(builder[pages[i]], 0, bytes, (int)pages[1 - i] * V7Image.PageSize, 25);
            bytes[pages[0] * V7Image.PageSize + 4000] ^= 1;

            foreach (var doc in Issue2826_Fixture.UpgradeAny(bytes)["rows"])
            {
                var id = doc["_id"].AsInt32;

                doc["data"].AsBinary.Should().Equal(Enumerable.Repeat((byte)id, sizes[id - 1]));
            }
        }

        /// <summary>
        /// The damage starts behind the page number and reaches into the first item
        /// </summary>
        [Theory]
        [InlineData("collection", 77)]
        [InlineData("collection", 0)]
        [InlineData("collection", 1)]
        [InlineData("collection", 3)]
        [InlineData("collection", 4)]
        [InlineData("index", 77)]
        [InlineData("index", 0)]
        [InlineData("index", 1)]
        [InlineData("index", 2)]
        [InlineData("index", 4)]
        [InlineData("data", 77)]
        [InlineData("data", 0)]
        [InlineData("data", 1)]
        [InlineData("data", 2)]
        [InlineData("data", 3)]
        public void Page_that_lost_all_but_its_number_is_read(string kind, byte type)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs("rows", 1, 60));
            builder.Build();
            var page = builder[kind == "collection" ? builder.CollectionPage(0) : kind == "index" ? rows[0].NodePage : rows[0].Page];
            var bytes = new byte[34];
            new Random(1).NextBytes(bytes);
            bytes[0] = type;
            bytes.CopyTo(page, 4);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Distinct().Count().Should().BeGreaterOrEqualTo(59);
            result.Messages().Should().Contain(x => x.Contains("start is lost") || x.StartsWith("The start of data page"));
        }

        [Fact]
        public void Exchanged_extend_pages_are_found_if_one_is_damaged()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Enumerable.Range(1, 2).Select(i => new BsonDocument { ["_id"] = i, ["data"] = Enumerable.Repeat((byte)i, 5000).ToArray() }).ToArray());
            builder.Build();
            var pages = rows.Select(x => x.Extend + 1).ToArray();
            var bytes = builder.ToArray();
            builder[pages[0]].CopyTo(bytes, pages[1] * V7Image.PageSize);
            builder[pages[1]].CopyTo(bytes, pages[0] * V7Image.PageSize);
            // behind the content
            bytes[pages[0] * V7Image.PageSize + 4000] ^= 1;

            Issue2826_Fixture.UpgradeAny(bytes).Ids("rows").Should().BeEquivalentTo(new[] { 1, 2 });
        }

        /// <summary>
        /// By chance, the lost header of a data page can have the type of another page, and its first block the index of another one
        /// </summary>
        [Theory]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(5)]
        [InlineData(209)]
        public void Data_page_with_any_header_loses_one_document_at_most(byte type)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs("rows", 1, 10));
            builder.Build();
            var page = rows[0].Page;
            Issue2826_Fixture.Garble(builder[page], 0);
            builder[page][4] = type;
            builder.Set(page, V7Image.ItemCount, (ushort)7000);
            builder.Set(page, rows[0].BlockOffset, rows[2].Index);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Distinct().Should().Contain(Enumerable.Range(2, 9));
            result.Messages().Should().Contain(x => x.StartsWith($"The start of data page {page} is lost. "));
        }

        /// <summary>
        /// Only the names were exchanged. The links between the entries tell that both pages are at their places.
        /// </summary>
        [Fact]
        public void Exchanged_names_of_index_pages_do_not_move_documents()
        {
            var builder = new V7Builder { IsOrdered = false };
            var small = builder.Add("one", Docs("one", 1, 5));
            var large = builder.Add("two", Docs("two", 1, 300));
            builder.Build();

            foreach (var page in large.Select(x => x.NodePage).Distinct())
            {
                var bytes = builder.ToArray();
                BitConverter.GetBytes(page).CopyTo(bytes, small[0].NodePage * V7Image.PageSize);
                BitConverter.GetBytes(small[0].NodePage).CopyTo(bytes, page * V7Image.PageSize);

                var result = Issue2826_Fixture.UpgradeAny(bytes);

                result.Ids("one").Should().BeEquivalentTo(Enumerable.Range(1, 5));
                result.Ids("two").Should().BeEquivalentTo(Enumerable.Range(1, 300));
                foreach (var name in new[] { "one", "two" }) result[name].Should().OnlyContain(x => x["from"] == name);
            }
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
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Document_key_with_an_old_length_is_no_damage(bool isOldInside)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", new[] { "new", "finished", "other" }.Select((x, i) => new BsonDocument { ["_id"] = new BsonDocument { ["n"] = i, ["state"] = x } }).ToArray());
            builder.Build();
            var length = BsonSerializer.Serialize(rows[1].Key.AsDocument).Length;
            builder.Set(rows[1].NodePage, rows[1].LinkOffset - length - 3, (ushort)(length - 5));
            // v4 reads whole elements, so it finds the end of the last one
            if (isOldInside) builder.Set(rows[1].NodePage, rows[1].LinkOffset - length, (uint)length - 5);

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
        public void Document_that_many_collections_name_is_copied_twice_at_most()
        {
            var builder = new V7Builder();
            var one = builder.Add("one", Docs("one", 1, 1))[0];
            var others = Enumerable.Range(0, 9).Select(i => builder.Add("c" + i, Docs("other", 1, 1))[0]).ToList();
            builder.Build();

            foreach (var other in others)
            {
                builder.Relink(other, one);
                Array.Clear(builder[other.Page], 0, V7Image.PageSize);
            }

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Where(x => x.Key != Issue2826_Fixture.Errors).SelectMany(x => x.Value).Count(x => x["from"] == "one").Should().BeInRange(1, 2);
            result.Messages().Should().Contain(x => x.Contains("several other collections already have that document"));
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
