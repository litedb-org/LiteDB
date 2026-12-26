using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Damaged parts of a v4 file that disagree about the owner of a document, or that must not be used as evidence
    /// </summary>
    public class Issue2826_Doubts_Tests
    {
        private static BsonDocument[] Docs(string from, int count, int size = 10) =>
            Enumerable.Range(1, count).Select(i => new BsonDocument { ["_id"] = i, ["from"] = from, ["text"] = new string('x', size) }).ToArray();

        /// <summary>
        /// All ways to name one data page with up to seven entries of four collections, against a plain count
        /// </summary>
        [Fact]
        public void Owner_of_a_page_has_more_entries_than_all_others()
        {
            for (var length = 1; length <= 7; length++)
            {
                for (var number = 0; number < 1 << (2 * length); number++)
                {
                    var entries = Enumerable.Range(0, length).Select(i => (number >> (2 * i)) & 3).ToList();
                    var owners = new DataOwnersV7();

                    foreach (var entry in entries) owners.Add(entry, new AddressV7(9, 0), true);

                    if (owners.HasConflict != entries.Distinct().Count() > 1) throw new InvalidOperationException("conflict: " + string.Join(",", entries));

                    for (var collection = 0; collection < 4; collection++)
                    {
                        var own = entries.Count(x => x == collection);
                        var expected = own - (length - own) >= 2 ? DataOwnerV7.Same : own - (length - own) == 1 ? DataOwnerV7.Likely :
                            entries.GroupBy(x => x).Any(x => x.Count() * 2 > length) ? DataOwnerV7.Other : DataOwnerV7.Unknown;

                        if (owners.GetOwner(collection, 9) != expected) throw new InvalidOperationException($"{collection}: {expected} expected for {string.Join(",", entries)}");
                    }
                }
            }
        }

        /// <summary>
        /// The start of an index page is lost, and the first entry of the next one has no levels and a key that ends with the page.
        /// Its links would be behind the end of the page.
        /// </summary>
        [Theory]
        [InlineData(4038)]
        [InlineData(4044)]
        [InlineData(4046)]
        public void Neighbour_without_links_does_not_end_the_upgrade(int keyLength)
        {
            var tested = 0;

            // the entries next to each other are on different pages, so only the links to other pages can prove a page
            V7Builder Create(out List<V7Builder.Entry> rows)
            {
                var builder = new V7Builder { IsOrdered = false };
                rows = builder.Add("rows", Enumerable.Range(1, 60).Select(i => new BsonDocument { ["_id"] = i.ToString("0000") + new string('k', 400), ["from"] = "rows" }).ToArray());
                return builder.Build();
            }

            Create(out var all);

            for (var i = 0; i + 1 < all.Count; i++)
            {
                // the next one is the first of its page
                if (all[i].NodePage == all[i + 1].NodePage || all[i + 1].LinkOffset != 25 + 19 + 404) continue;

                var builder = Create(out var rows);
                Array.Clear(builder[rows[i].NodePage], 0, 25);
                builder[rows[i + 1].NodePage][25 + 2] = 0;
                builder.Set(rows[i + 1].NodePage, 25 + 16, (ushort)keyLength);

                var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

                result["rows"].Should().NotBeEmpty();
                if (result["rows"].Count < 60) result["_rebuild_errors"].Should().Contain(x => x["message"].AsString.Contains($"{result["rows"].Count} were read"));
                tested++;
            }

            tested.Should().BeGreaterThan(1);
        }

        /// <summary>
        /// The name of a collection is damaged in the header and in its page, and is then that of another collection
        /// </summary>
        [Fact]
        public void Two_pages_with_the_same_name_do_not_replace_each_other()
        {
            var builder = new V7Builder();
            builder.Add("a1", Docs("a1", 5));
            builder.Add("a2", Docs("a2", 5));
            builder.Build();
            foreach (var page in new[] { 0u, builder.CollectionPage(1) })
            {
                var content = builder[page];
                var position = Enumerable.Range(25, 200).Single(i => content[i] == 'a' && content[i + 1] == '2');
                content[position + 1] = (byte)'1';
            }

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["a1"].Should().HaveCount(5).And.OnlyContain(x => x["from"] == "a1");
            result["_rebuild_errors"].Should().Contain(x => x["message"].AsString.Contains("has the same name as page"));
        }

        [Fact]
        public void Equal_numbers_have_equal_hashes()
        {
            var values = new[] { double.NaN, BitConverter.Int64BitsToDouble(0x7FF8000000000001), BitConverter.Int64BitsToDouble(0x7FF0000000000001), -double.NaN, 0.0, -0.0, double.PositiveInfinity }
                .Select(x => new BsonValue(x)).ToList();

            foreach (var x in values)
            {
                foreach (var y in values.Where(y => IdComparerV7.Instance.Equals(x, y))) IdComparerV7.Instance.GetHashCode(x).Should().Be(IdComparerV7.Instance.GetHashCode(y));
            }

            IdComparerV7.Instance.Equals(values[0], values[1]).Should().BeTrue();
        }

        /// <summary>
        /// The source has rows of an older report, and their numbers leave no room
        /// </summary>
        [Theory]
        [InlineData(int.MaxValue)]
        [InlineData(int.MaxValue - 1)]
        [InlineData(7)]
        public void Report_is_added_to_an_old_one(int lastId)
        {
            var builder = new V7Builder();
            builder.Add("_rebuild_errors", new BsonDocument { ["_id"] = int.MinValue, ["message"] = "old" }, new BsonDocument { ["_id"] = lastId, ["message"] = "old" });
            var rows = builder.Add("rows", Docs("rows", 3, 9000));
            builder.Build();
            foreach (var row in rows) builder.Set(row.Extend, V7Image.NextPage, 1_000_000u);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["rows"].Should().HaveCount(3);
            result["_rebuild_errors"].Count(x => x["message"] == "old").Should().Be(2);
            result["_rebuild_errors"].Count.Should().BeGreaterThan(4);
        }

        /// <summary>
        /// The header is an old copy, and the name of the collection page behind its end is lost
        /// </summary>
        [Fact]
        public void Collection_without_a_name_behind_the_end_is_reported()
        {
            var builder = new V7Builder();
            builder.Add("a", Docs("a", 3));
            builder.Add("b", Docs("b", 3));
            builder.Build(1).Set(0, 59, 2u);
            for (var i = 25; i < 41; i++) builder[builder.CollectionPage(1)][i] = 0xEE;

            Issue2826_Fixture.UpgradeAny(builder.ToArray()).Messages().Should().Contain(x => x.Contains("is that of a collection whose name is lost"));
        }

        /// <summary>
        /// The last page of a document has the type of an index page, and an index leads to it. The document proves that it is an extend page.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void Extend_page_in_an_index_does_not_end_the_upgrade(int ordinal)
        {
            var builder = new V7Builder();
            var rows = new[] { "a", "b" }.Select(name => builder.Add(name, Enumerable.Range(1, 5).Select(i => new BsonDocument { ["_id"] = i, ["from"] = name, ["text"] = new string('x', i == 2 ? 4080 : 10) }).ToArray())).ToArray();
            builder.Build();
            var last = rows[ordinal][1].Extend + 1;
            builder[last][4] = 3;

            // the last entry of the index of this collection
            builder.Set(builder.CollectionPage(ordinal), 25 + 4 + 1 + 12 + 4 + 3 + 1 + 6, last);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            foreach (var name in new[] { "a", "b" })
            {
                result.Ids(name).Should().Equal(1, 2, 3, 4, 5);
                result[name].Should().OnlyContain(x => x["from"] == name);
            }
        }

        /// <summary>
        /// Bytes behind the last document look like a block that ends with the page, and has no room for a document
        /// </summary>
        [Theory]
        [InlineData(4085, 1)]
        [InlineData(4085, 3)]
        [InlineData(4086, 2)]
        [InlineData(4087, 1)]
        public void Block_at_the_end_of_a_page_does_not_end_the_upgrade(int position, int length)
        {
            var builder = new V7Builder();
            var docs = Docs("rows", 3);
            docs[0]["text"] = new string('x', position - 25 - 8 - BsonSerializer.Serialize(docs[0]).Length + 10);
            var rows = builder.Add("rows", docs);
            builder.Build();
            var page = rows[0].Page;
            rows[1].Page.Should().NotBe(page);
            builder.Set(page, position, (ushort)9);
            builder.Set(page, position + 2, V7Image.None);
            builder.Set(page, position + 6, (ushort)length);

            Issue2826_Fixture.UpgradeAny(builder.ToArray()).Ids("rows").Should().Equal(1, 2, 3);
        }

        /// <summary>
        /// v4 counts the characters of the names in its header, not the bytes
        /// </summary>
        [Fact]
        public void Names_with_long_characters_have_room()
        {
            var builder = new V7Builder();
            var names = Enumerable.Range(10, 29).Select(i => new string('\u00e9', 58) + i).ToList();
            foreach (var name in names) builder.Add(name, Docs(name, 2));
            builder.Build();
            builder.Set(0, 25 + 27 + 1 + 2 + 4 + 4 + 2 + 36 + 1 + 4 + 118, 9999u);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            foreach (var name in names) result[name].Should().HaveCount(2);
        }

        /// <summary>
        /// A collection without a readable page has nothing to copy, so its damaged name must not end the upgrade
        /// </summary>
        [Fact]
        public void Damaged_name_of_a_lost_collection_does_not_end_the_upgrade()
        {
            var builder = new V7Builder();
            builder.Add("other", Docs("other", 5));
            builder.Add("11", Docs("q1", 5));
            builder.Build();
            Array.Clear(builder[builder.CollectionPage(1)], 0, V7Image.PageSize);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["other"].Should().HaveCount(5);
            result.Messages().Should().Contain(x => x.StartsWith("Collection `11` cannot be read"));
        }

        /// <summary>
        /// The bytes of the last document of a page contain blocks, and the document in front of it is damaged
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public void Blocks_inside_a_document_do_not_hide_it(int count)
        {
            var docs = Docs("rows", 6, 60);
            docs[5]["data"] = Enumerable.Range(20, count).SelectMany(i => new byte[] { (byte)i, 0, 255, 255, 255, 255, 5, 0, 5, 0, 0, 0, 0 }).ToArray();
            var builder = new V7Builder();
            var rows = builder.Add("rows", docs);
            builder.Build();
            Array.Clear(builder[rows[4].Page], rows[4].BlockOffset, 16);

            Issue2826_Fixture.UpgradeAny(builder.ToArray()).Ids("rows").Should().Equal(1, 2, 3, 4, 6);
        }

        /// <summary>
        /// A page has lost its type, and one of its documents is damaged
        /// </summary>
        [Theory]
        [InlineData(15)]
        [InlineData(28)]
        public void Lost_type_and_a_damaged_document_lose_only_that_document(int damaged)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs("rows", 30, 60));
            builder.Build();
            var page = builder[rows[0].Page];
            rows[29].Page.Should().Be(rows[0].Page);
            Array.Clear(page, rows[damaged].BlockOffset, 16);
            page[4] = 196;

            Issue2826_Fixture.UpgradeAny(builder.ToArray()).Ids("rows").Should().Equal(Enumerable.Range(1, 30).Where(x => x != damaged + 1));
        }

        /// <summary>
        /// One sector of a data page has the content of another collection, whose documents have the same _ids
        /// </summary>
        [Theory]
        [InlineData(21)]
        [InlineData(31)]
        [InlineData(45)]
        public void Sector_of_another_collection_gives_no_foreign_documents(int size)
        {
            var builder = new V7Builder();
            var a = builder.Add("a", Docs("a", 40, 30));
            var b = builder.Add("b", Docs("b", 40, size));
            builder.Build();
            Buffer.BlockCopy(builder[b[0].Page], 1024, builder[a[0].Page], 1024, 512);

            Issue2826_Fixture.UpgradeAny(builder.ToArray())["a"].Should().OnlyContain(x => x["from"] == "a");
        }

        /// <summary>
        /// A document whose damaged link leads to another one does not hide that one, which has no data block any more
        /// </summary>
        [Fact]
        public void Failed_link_does_not_hide_a_document_without_a_block()
        {
            var builder = new V7Builder();
            var first = builder.Add("a", new BsonDocument { ["_id"] = 1, ["data"] = new byte[13000] });
            var second = builder.Add("b", new BsonDocument { ["_id"] = 76, ["data"] = new byte[5] }, new BsonDocument { ["_id"] = 77, ["data"] = new byte[5000] });
            builder.Build();
            builder.Set(first[0].Extend, V7Image.NextPage, second[1].Extend);
            builder.Set(first[0].Extend + 1, V7Image.PrevPage, 1_000_000u);
            Array.Clear(builder[second[1].Page], second[1].BlockOffset, 8);
            builder.Set(second[1].Page, V7Image.ItemCount, (ushort)1);

            Issue2826_Fixture.UpgradeAny(builder.ToArray()).Messages().Should().Contain(x => x.StartsWith("No data block leads to the extend pages of ") && x.Contains($"{second[1].Extend} (_id 77)"));
        }
    }
}
