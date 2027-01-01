using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Damage of a part of a page must not hide the items around it
    /// </summary>
    public class Issue2826_Behind_Tests
    {
        private static BsonDocument[] Docs(string from, int first, int count, int size = 10) =>
            Enumerable.Range(first, count).Select(i => new BsonDocument { ["_id"] = i, ["from"] = from, ["data"] = new byte[size] }).ToArray();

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

        /// <summary>
        /// The ids have no order, so most links of the entries behind the damage lead into the damaged part, which tells nothing
        /// </summary>
        [Theory]
        [InlineData(32, 24)]
        [InlineData(1056, 26)]
        public void Two_lost_sectors_do_not_hide_the_entries_behind_them(int start, int touched)
        {
            var builder = new V7Builder { IsOrdered = false };
            var rows = builder.Add("rows", Docs("rows", 1, 60, 2500));
            builder.Build();
            Array.Clear(builder[rows[0].NodePage], start, 1024);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Distinct().Count().Should().BeGreaterOrEqualTo(60 - touched);
            result.Messages().Should().NotBeEmpty();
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
        /// The last bytes of a document can look like a block that names an extend page
        /// </summary>
        [Fact]
        public void Last_document_behind_damage_is_read_if_it_ends_with_the_number_of_an_extend_page()
        {
            var builder = new V7Builder();
            var large = builder.Add("large", Docs("large", 1, 1, 9000));
            // the first page behind the header, a page that v4 never uses, and two collections
            var rows = builder.Add("rows", Enumerable.Range(1, 2).Select(i => new BsonDocument { ["_id"] = i, ["data"] = new byte[1500], ["amount"] = 4 }).ToArray());
            builder.Build();
            large[0].Extend.Should().Be(4);
            Array.Clear(builder[rows[0].Page], rows[0].BlockOffset, 16);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Contain(2);
            result.Ids("large").Should().Equal(1);
        }

        /// <summary>
        /// A part of a data page was written over the unused end of a page, whose name, number and type are intact
        /// </summary>
        [Fact]
        public void Blocks_behind_the_content_do_not_change_the_type_of_a_page()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs("rows", 1, 60));
            builder.Add("large", Docs("large", 101, 60, 40));
            builder.Build();
            var source = builder[rows[0].Page];

            foreach (var page in new[] { builder.CollectionPage(0), rows[0].NodePage })
            {
                var bytes = builder.ToArray();
                var length = Math.Min(1000, V7Image.PageSize - rows[50].BlockOffset);
                Buffer.BlockCopy(source, rows[50].BlockOffset, bytes, ((int)page + 1) * V7Image.PageSize - 1000, length);

                var result = Issue2826_Fixture.UpgradeAny(bytes);

                result.Ids("rows").Should().BeEquivalentTo(Enumerable.Range(1, 60));
                result.Messages().Should().NotContain(x => x.Contains("start of data page"));
            }
        }

        /// <summary>
        /// A collection page with these indexes, as v4 writes it
        /// </summary>
        private static byte[] CollectionPage(params string[] indexes)
        {
            var page = new byte[V7Image.PageSize];

            using (var writer = new BinaryWriter(new MemoryStream(page)))
            {
                writer.Write(7u);
                writer.Write((byte)2);
                writer.BaseStream.Position = 25;
                writer.Write(4);
                writer.Write(Encoding.ASCII.GetBytes("rows"));
                writer.Write(0L);
                writer.Write(V7Image.None);

                for (var slot = 0; slot < 16; slot++)
                {
                    var name = Encoding.UTF8.GetBytes(slot < indexes.Length ? indexes[slot] : "");
                    writer.Write(name.Length);
                    writer.Write(name);
                    writer.Write(slot == 0);
                    for (var i = 0; i < 2; i++)
                    {
                        writer.Write(name.Length > 0 ? 8u : V7Image.None);
                        writer.Write(name.Length > 0 ? (ushort)i : ushort.MaxValue);
                    }
                    writer.Write(V7Image.None);
                }
            }

            return page;
        }

        private static readonly string[] AllIndexes = new[] { "_id" }.Concat(Enumerable.Range(1, 15).Select(i => $"index{i:d2}=UPPER($.field{i:d2})")).ToArray();

        [Fact]
        public void Lost_name_of_the_last_index_is_reported()
        {
            var page = CollectionPage(AllIndexes);
            var last = Encoding.ASCII.GetString(page).IndexOf("index15");

            new PageV7(7, page).Damage.Should().BeNull();
            Array.Clear(page, last - 4, 16);
            var read = new PageV7(7, page);

            read.Damage.Should().NotBeNull();
            read.Indexes.Should().HaveCount(15);
        }

        /// <summary>
        /// Only the header still tells that this is a collection page
        /// </summary>
        [Fact]
        public void Indexes_behind_a_lost_sector_of_a_collection_page_are_found()
        {
            var page = CollectionPage(AllIndexes);
            Array.Clear(page, 0, 512);
            PageRepairV7 Find(bool isNamed) => PageRepairV7.FindStart(page, 7, 100, isNamed, new Lazy<PageRepairV7>(() => PageRepairV7.Find(page, 100)), x => false, x => null);

            Find(false).Should().BeNull();
            Find(true).Apply(page);
            var read = new PageV7(7, page);

            read.PageType.Should().Be(2);
            read.Indexes.Count.Should().BeInRange(3, 14);
            // the slots prove which entries of an index page belong to which index
            foreach (var index in read.Indexes) index.Name.Should().Be($"index{index.Slot:d2}");
        }

        [Fact]
        public void Lost_end_of_the_list_of_indexes_does_not_move_the_others()
        {
            var page = CollectionPage("_id", "one", "two", "three");
            var end = Encoding.ASCII.GetString(page).IndexOf("three") + 5 + 17;
            Array.Clear(page, end, 512);

            var read = new PageV7(7, page);

            read.Indexes.Select(x => x.Slot + x.Name).Should().Equal("0_id", "1one", "2two", "3three");
        }

        /// <summary>
        /// v4 has no limit for the length of a path
        /// </summary>
        [Fact]
        public void Long_index_does_not_prevent_a_repair_of_the_collection_page()
        {
            var builder = new V7Builder { SecondIndex = "path=$." + string.Join(".", Enumerable.Repeat(new string('x', 100), 8)) };
            builder.Add("rows", Docs("rows", 1, 10));
            builder.Build();
            Array.Clear(builder[builder.CollectionPage(0)], 16, 16);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().BeEquivalentTo(Enumerable.Range(1, 10));
            result.Messages().Should().NotBeEmpty();
        }

        /// <summary>
        /// The upgrade creates each name once
        /// </summary>
        [Fact]
        public void Changed_name_of_an_index_does_not_fail_the_upgrade_if_another_one_has_it()
        {
            var image = new V7Image(encrypted: false);
            var name = Corpus.Collections.First(x => image.Indexes(x).Count > 2);
            var indexes = image.Indexes(name);
            var page = image[image.CollectionPage(name)];
            // the shorter name in the length of the longer one: characters that are not valid in a name are left out
            var names = indexes.Skip(1).OrderBy(x => x.Name.Split('=')[0].Length).ToList();
            var changed = names[names.Count - 1];
            var other = names[0].Name.Split('=')[0];
            Encoding.ASCII.GetBytes(other.PadRight(changed.Name.Split('=')[0].Length, '-')).CopyTo(page, changed.NameOffset);

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().BeEmpty();
            result.Errors.Should().ContainSingle(x => x.Contains($"has the name `{other}_2` in this version"));
        }
    }
}
