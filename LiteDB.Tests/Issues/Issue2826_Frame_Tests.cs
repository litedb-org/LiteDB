using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// A repair must give the right value or none, and a page at a wrong place must not mix two collections
    /// </summary>
    public class Issue2826_Frame_Tests
    {
        private const uint Nowhere = 1_000_000u;
        private const int Pages = 100_000;

        private static BsonDocument[] Docs(string from, int first, int count, int size = 0) => Enumerable.Range(first, count)
            .Select(i => new BsonDocument { ["_id"] = i, ["from"] = from, ["data"] = new byte[size] }).ToArray();

        /// <summary>Each value of the frame of real index pages, with many wrong values</summary>
        [Fact]
        public void Repair_gives_the_right_value_or_none()
        {
            var image = new V7Image(false);
            var repaired = 0;
            var total = 0;

            void Check(uint page, int offset, int size, IEnumerable<int> values)
            {
                var intact = image[page];

                foreach (var value in values)
                {
                    var damaged = (byte[])intact.Clone();

                    for (var i = 0; i < size; i++) damaged[offset + i] = (byte)(value >> (8 * i));

                    if (damaged.SequenceEqual(intact)) continue;

                    total++;

                    var repair = PageRepairV7.Find(damaged, image.PageCount);

                    if (repair == null) continue;

                    repair.Apply(damaged);

                    if (repair.Items >= 0) repair.Items.Should().Be(image.UInt16(page, V7Image.ItemCount));
                    else damaged.Should().Equal(intact, "page {0}, offset {1} = {2}: {3}", page, offset, value, repair.Message);

                    repaired++;
                }
            }

            foreach (var name in Corpus.Collections)
            {
                foreach (var index in image.Indexes(name))
                {
                    var page = index.HeadPage;

                    PageRepairV7.Find(image[page], image.PageCount).Should().BeNull();
                    Check(page, V7Image.ItemCount, 2, Enumerable.Range(0, 200));

                    foreach (var node in image.Nodes(page))
                    {
                        Check(page, node.Offset + 2, 1, new[] { 0, 1, 2, 3, 4, 5, 9, 33, node.Levels + 128 });
                        Check(page, node.Offset + 16, 2, Enumerable.Range(0, 8).Select(x => image.UInt16(page, node.Offset + 16) ^ (1 << x)).Concat(new[] { 0, 1, 25, 37, 600 }));
                    }

                    foreach (var node in image.Nodes(page).Where((_, i) => i % 5 == 0))
                    {
                        foreach (var link in new[] { node.DataBlockOffset, node.PrevOffset(), node.NextOffset() }) Check(page, link, 4, new[] { 0, 1, -1, 77 });
                    }
                }
            }

            repaired.Should().BeGreaterThan(total / 2);
        }

        [Theory]
        [InlineData(2)] // levels
        [InlineData(16)] // key length
        public void Damaged_entry_with_a_long_key_loses_nothing(int field)
        {
            var ids = Enumerable.Range(1, 5).Select(i => "user-account-000" + i).ToArray();
            var builder = new V7Builder();
            var rows = builder.Add("rows", ids.Select(x => new BsonDocument { ["_id"] = x, ["data"] = new byte[2500] }).ToArray());
            builder.Build();

            foreach (var row in rows)
            {
                var offset = row.LinkOffset - ids[0].Length - 19 + field;

                builder[row.NodePage][offset]++;

                var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

                result["rows"].Select(x => x["_id"].AsString).Should().Equal(ids);
                result.Messages().Should().ContainSingle().Which.Should().Contain(field == 2 ? "has 2 levels instead of 1" : "is 18 instead of 17");
                builder[row.NodePage][offset]--;
            }
        }

        [Fact]
        public void Damaged_link_does_not_change_a_length()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Enumerable.Range(1, 200).Select(i => new BsonDocument { ["_id"] = "k" + i, ["data"] = new byte[3000] }).ToArray());
            builder.Build();
            var last = rows.Last(x => x.NodePage == rows[0].NodePage);
            builder.Set(last.NodePage, last.LinkOffset + 6, V7Image.None);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["rows"].Should().HaveCount(200);
            result.Messages().Should().NotContain(x => x.Contains("was repaired"));
        }

        [Fact]
        public void Two_damages_of_a_page_are_not_repaired()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs("rows", 1, 5));
            builder.Build();
            builder[rows[1].Page][rows[1].BlockOffset + 7] ^= 1;
            builder[rows[3].Page][rows[3].BlockOffset + 7] ^= 1;
            builder.Set(rows[1].NodePage, rows[1].LinkOffset - 7, (ushort)260);
            builder.Set(rows[1].NodePage, V7Image.ItemCount, (ushort)3);

            PageRepairV7.Find(builder[rows[1].Page], Pages).Should().BeNull();
            PageRepairV7.Find(builder[rows[1].NodePage], Pages).Should().BeNull();
        }

        [Fact]
        public void Repair_of_a_hostile_page_is_fast()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Enumerable.Range(1, 88).Select(i => new BsonDocument { ["_id"] = ((char)(48 + i)).ToString() }).ToArray());
            builder.Build();
            var index = builder[rows[60].NodePage];
            var collection = builder[builder.CollectionPage(0)];
            builder.Set(rows[60].NodePage, rows[60].LinkOffset, 1u);
            collection[4070] = 1;

            foreach (var page in new[] { index, collection })
            {
                PageRepairV7.Find(page, Pages);
                var watch = Stopwatch.StartNew();
                for (var i = 0; i < 200; i++) PageRepairV7.Find(page, Pages);

                // 0.1 ms each, and much more on a busy computer
                watch.ElapsedMilliseconds.Should().BeLessThan(600);
            }
        }

        /// <summary>Every bit of every length on real collection and data pages</summary>
        [Fact]
        public void Wrong_length_of_a_name_or_a_document_is_repaired()
        {
            var image = new V7Image(false);
            var missed = new List<string>();

            void Check(uint page, int offset, int size)
            {
                for (var bit = 0; bit < size * 8; bit++)
                {
                    var damaged = (byte[])image[page].Clone();
                    damaged[offset + bit / 8] ^= (byte)(1 << (bit % 8));

                    var repair = PageRepairV7.Find(damaged, image.PageCount);
                    if (repair != null && repair.Items < 0) repair.Apply(damaged);
                    if (damaged.SequenceEqual(image[page]) == false) missed.Add($"bit {bit} at {page}+{offset}: {repair?.Message}");
                }
            }

            foreach (var name in Corpus.Collections)
            {
                foreach (var index in image.Indexes(name)) Check(image.CollectionPage(name), index.NameOffset - 4, 4);
                foreach (var block in image.Documents(name).Values.Where(x => x.Extend == V7Image.None)) Check(block.Page, block.DataOffset - 2, 6);
            }

            missed.Should().BeEmpty();
        }

        [Fact]
        public void Wrong_link_in_the_last_entry_of_a_page_is_no_wrong_length()
        {
            var image = new V7Image(false);

            foreach (var page in Enumerable.Range(2, image.PageCount - 2).Select(x => (uint)x).Where(x => image[x][4] == 3))
            {
                var node = image.Nodes(page).Last();

                for (var offset = node.DataBlockOffset; offset < node.NextOffset(node.Levels - 1) + 6; offset++)
                {
                    foreach (var value in new byte[] { 5, 200 })
                    {
                        var damaged = (byte[])image[page].Clone();
                        damaged[offset] = value;
                        PageRepairV7.Find(damaged, image.PageCount)?.Message.Should().BeNull("page {0}, offset {1} = {2}", page, offset, value);
                    }
                }
            }
        }

        [Fact]
        public void Lost_entries_are_no_wrong_count()
        {
            var image = new V7Image(false);

            foreach (var index in Corpus.Collections.SelectMany(x => image.Indexes(x)))
            {
                var nodes = image.Nodes(index.HeadPage);
                var damaged = (byte[])image[index.HeadPage].Clone();
                var first = nodes[nodes.Count - 4].Offset;
                Array.Clear(damaged, first, damaged.Length - first);

                PageRepairV7.Find(damaged, image.PageCount).Items.Should().Be(nodes.Count - 4);
            }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(77)]
        public void Type_of_a_full_extend_page_is_repaired(int type)
        {
            var builder = new V7Builder();
            var page = builder.Add("rows", Docs("rows", 1, 3, 9000))[0].Extend;
            builder.Build();
            page = builder.CollectionPage(0) + 1;
            builder[page][4].Should().Be(5);
            builder[page][4] = (byte)type;

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 2, 3);
            result.Messages().Should().ContainSingle().Which.Should().StartWith($"Page {page} was repaired: its type is {type}, but its content is that of type 5");
        }

        [Fact]
        public void Length_of_a_block_with_extend_pages_is_repaired()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs("rows", 1, 3, 9000));
            builder.Build().Set(rows[1].Page, rows[1].BlockOffset + 6, (ushort)5);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 2, 3);
            result.Messages().Should().ContainSingle().Which.Should().Contain("the length of document 2 of 3 is 5 instead of 0");
        }

        [Theory]
        [InlineData(0, 4070)]
        [InlineData(0, 4072)]
        [InlineData(0, 0)]
        [InlineData(0, 65535)]
        [InlineData(1, 1)]
        [InlineData(2, 0)]
        [InlineData(2, 857)]
        [InlineData(2, 60000)]
        public void Damaged_number_of_bytes_in_an_extend_page_loses_nothing(int number, int count)
        {
            var builder = new V7Builder();
            var row = builder.Add("rows", Docs("rows", 1, 1, 9000))[0];
            builder.Build().Set(row.Extend + (uint)number, V7Image.ItemCount, (ushort)count);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1);
            result["rows"][0]["data"].AsBinary.Should().HaveCount(9000);
            result.Messages().Should().ContainSingle().Which.Should().Contain($"its extend page {row.Extend + number} counts {count} instead of ");
        }

        [Theory]
        [InlineData("data")]
        [InlineData("extend")]
        [InlineData("index")]
        public void Page_that_was_copied_over_another_one_does_not_mix_collections(string kind)
        {
            var builder = new V7Builder();
            var one = builder.Add("one", Docs("one", 1, 3, kind == "extend" ? 4030 : 100))[0];
            var two = builder.Add("two", Docs("two", 1, 3, kind == "extend" ? 4030 : 100))[0];
            builder.Build();
            uint Page(V7Builder.Entry entry) => kind == "data" ? entry.Page : kind == "extend" ? entry.Extend : entry.NodePage;
            builder[Page(one)].CopyTo(builder[Page(two)], 0);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("one").Should().Equal(1, 2, 3);
            result["one"].Should().OnlyContain(x => x["from"] == "one");
            result["two"].All(x => x["from"] == "two").Should().BeTrue();
            result.Messages().Should().Contain($"Page {Page(two)} has the content of page {Page(one)}, so its own content is lost");
            result.Messages().Should().Contain(x => x.StartsWith("v4 counted 3 documents in collection `two`"));
        }

        [Theory]
        [InlineData("data")]
        [InlineData("extend")]
        public void Page_that_can_be_an_old_copy_of_another_one_is_reported(string kind)
        {
            // the page id of one page is damaged, and the other page exists
            var builder = new V7Builder();
            var one = builder.Add("one", Docs("one", 1, 1, 4030))[0];
            var two = builder.Add("two", Docs("two", 1, 1, 4030))[0];
            builder.Build();
            builder.Set(kind == "data" ? two.Page : two.Extend, 0, kind == "data" ? one.Page : one.Extend);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("one").Should().Equal(1);
            result["two"].Should().ContainSingle().Which["from"].AsString.Should().Be("two");
            result.Messages().Should().ContainSingle(x => x.Contains($"names itself {(kind == "data" ? one.Page : one.Extend)}, which exists as well. It can be an old copy"));
        }

        [Fact]
        public void Old_copy_behind_the_end_is_not_exchanged()
        {
            var builder = new V7Builder();
            var row = builder.Add("rows", Docs("rows", 1, 1, 100))[0];
            var bytes = builder.Build().ToArray();
            var end = (uint)(bytes.Length / V7Image.PageSize);
            var old = (byte[])builder[row.Page].Clone();
            old[row.BlockOffset + 8 + 4 + 9 + 1 + 5 + 4] ^= 1; // first letter of `from`
            builder.Set(row.Page, 0, end);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray().Concat(old).ToArray());

            result["rows"].Should().ContainSingle().Which["from"].AsString.Should().Be("rows");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Index_page_with_the_id_of_another_one_loses_nothing(bool isLinked)
        {
            var builder = new V7Builder();
            var one = builder.Add("one", Docs("one", 1, 4));
            var two = builder.Add("two", Docs("two", 1, 4));
            builder.Build().Set(one[0].NodePage, 0, two[0].NodePage);
            if (isLinked) builder.Set(one[1].NodePage, one[1].LinkOffset + 12, two[0].NodePage);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            foreach (var name in new[] { "one", "two" })
            {
                result.Ids(name).Should().Equal(1, 2, 3, 4);
                result[name].Should().OnlyContain(x => x["from"] == name);
            }
        }

        [Fact]
        public void Old_index_page_at_a_wrong_place_is_not_used()
        {
            // not the same as the current page, so only its links tell
            var builder = new V7Builder();
            var one = builder.Add("one", Docs("one", 1, 4))[0];
            var two = builder.Add("two", Docs("two", 1, 4))[0];
            builder.Build();
            builder[two.NodePage].CopyTo(builder[one.NodePage], 0);
            builder[one.NodePage][V7Image.ItemCount + 2] ^= 1; // number of free bytes

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("two").Should().Equal(1, 2, 3, 4);
            result["two"].Should().OnlyContain(x => x["from"] == "two");
            result["one"].All(x => x["from"] == "one").Should().BeTrue();
        }

        [Fact]
        public void Index_of_a_readable_collection_is_not_called_unknown()
        {
            var builder = new V7Builder();
            builder.Add("aa", Docs("aa", 1, 3));
            var row = builder.Add("bb", Docs("bb", 1, 3))[0];
            builder.Build();
            Array.Clear(builder[builder.CollectionPage(0)], 0, V7Image.PageSize);
            Array.Clear(builder[row.Page], 0, V7Image.PageSize);

            Issue2826_Fixture.UpgradeAny(builder.ToArray()).Messages().Should().NotContain(x => x.Contains("whose collection is unknown"));
        }

        [Fact]
        public void Keys_that_differ_from_the_id_in_a_healthy_file()
        {
            bool IsEqual(BsonValue key, BsonValue id) => ContentReaderV7.IsEqualInV4(key, id);
            DateTime Date(int year, int month, int day, int hour) => new DateTime(year, month, day, hour, 0, 0, DateTimeKind.Utc);

            IsEqual(new BsonArray { 1 }, new BsonArray { 2 }).Should().BeTrue();
            IsEqual(new BsonDocument { ["a"] = 0.1, ["b"] = 1 }, new BsonDocument { ["a"] = 0.1m, ["b"] = 1 }).Should().BeTrue();
            IsEqual(new BsonDocument { ["a"] = 1 }, new BsonDocument { ["a"] = 2 }).Should().BeFalse();
            IsEqual(new BsonDocument { ["a"] = 1 }, new BsonDocument { ["a"] = 1, ["b"] = 2 }).Should().BeFalse();
            IsEqual(Date(1, 1, 1, 5), Date(1, 1, 1, 0)).Should().BeTrue();
            IsEqual(Date(9999, 12, 31, 5), Date(9999, 12, 31, 23)).Should().BeTrue();
            IsEqual(Date(1, 1, 3, 0), Date(1, 1, 1, 0)).Should().BeFalse();
            IsEqual("1", 1).Should().BeFalse();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Wrong_type_of_the_header_page_is_repaired(bool encrypted)
        {
            var image = new V7Image(encrypted);
            image[0][4] = 0;
            var result = Issue2826_Fixture.Upgrade(image);
            result.Lost.Should().BeEmpty();
            result.Errors.Should().ContainSingle().Which.Should().StartWith("Page 0 was repaired: its type is 0");
        }

        [Fact]
        public void Count_of_a_single_extend_page_is_not_needed()
        {
            var b = new V7Builder();
            var rows = b.Add("rows", new BsonDocument { ["_id"] = 1, ["data"] = Enumerable.Repeat((byte)7, 4045).ToArray() });
            b.Build();
            b.Set(rows[0].Extend, V7Image.ItemCount, (ushort)0);
            var r = Issue2826_Fixture.UpgradeAny(b.ToArray());
            r["rows"].Should().ContainSingle().Which["data"].AsBinary.Should().Equal(Enumerable.Repeat((byte)7, 4045));
            r.Messages().Should().ContainSingle().Which.Should().Contain("counts 0 instead of ");
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void Zeros_behind_the_last_document_are_not_listed_as_documents(int broken)
        {
            // the first or the second block has a link of zeros, and the header counts 300 blocks too many
            var b = new V7Builder();
            var rows = b.Add("rows", Enumerable.Range(1, 3).Select(i => new BsonDocument { ["_id"] = i, ["data"] = new byte[i == broken + 1 ? 5000 : 100] }).ToArray());
            b.Build();
            var page = rows[broken].Page;
            b.Set(page, V7Image.ItemCount, (ushort)(BitConverter.ToUInt16(b[page], V7Image.ItemCount) + 300));
            var block = broken == 0 ? 25 : 25 + 8 + BitConverter.ToUInt16(b[page], 31);
            BitConverter.ToUInt32(b[page], block + 2).Should().Be(rows[broken].Extend);
            b.Set(page, block + 2, 0u);
            var r = Issue2826_Fixture.UpgradeAny(b.ToArray());
            r["rows"].Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(Enumerable.Range(1, 3).Where(i => i != broken + 1));
            r.Messages().Should().Contain(x => x.Contains("only zeros follow")).And.HaveCountLessThan(6);
        }

        [Fact]
        public void Spelling_of_the_id_is_kept()
        {
            // v4 has two fields in this document: _ID and _id
            var raw = new byte[] { 23, 0, 0, 0, 0x10, (byte)'_', (byte)'I', (byte)'D', 0, 7, 0, 0, 0, 0x10, (byte)'_', (byte)'i', (byte)'d', 0, 1, 0, 0, 0, 0 };
            var b = new V7Builder();
            b.Add("rows", new V7Builder.Entry { Key = 1, Document = raw });
            var row = Issue2826_Fixture.UpgradeAny(b.Build().ToArray())["rows"].Should().ContainSingle().Subject;
            row.Keys.Should().Equal("_id");
            row["_id"].AsInt32.Should().Be(1);
        }

        [Theory]
        [InlineData("COUNT($.a[@.b[@.c[@.d = 1] = 1] = 1])", false)]
        [InlineData("COUNT($.a[@.b = 1]) + COUNT($.a[@.b = 1]) + COUNT($.a[@.b = 1])", true)]
        [InlineData("$.a[0].b[*].c[1].d[2]", true)]
        [InlineData("[$.a,[$.b,[$.c,[$.d]]]]", true)]
        [InlineData("$.a[@.price > $.max].name", false)]
        [InlineData("$.a[$.a = $.a]", false)]
        [InlineData("$.a[@.price > 5].name", true)]
        [InlineData("$.a[*].$.a[*]", false)]
        [InlineData("COUNT($.a[*].($.a[*]))", false)]
        [InlineData("MAX($.a[*].COUNT($.a[*]))", false)]
        [InlineData("$.a[*].$id", true)]
        [InlineData("$.a[@.n = 4].$id", true)]
        [InlineData("$.a[COUNT($.a[*]) = @]", false)]
        [InlineData("$.a[@ = $.b + $.b]", false)]
        [InlineData("RPAD($.a, 1900000000, 'b')", false)]
        [InlineData("RPAD($.a, 10, 'b')", true)]
        [InlineData("LPAD(SUBSTRING($.a, 0, 5), 10, 'b')", true)]
        [InlineData("LPAD(SUBSTRING($.a, 0, 5), 10000, 'b')", false)]
        [InlineData("FORMAT($.a, 'D1000000')", false)]
        [InlineData("FORMAT($.a, 'D001000')", false)]
        [InlineData("FORMAT($.a, $.b)", false)]
        [InlineData("FORMAT($.a, 'yyyyMMdd')", true)]
        [InlineData("FORMAT($.a, '0000000000.00')", true)]
        [InlineData("FORMAT($.a, 'D' + '9999999')", false)]
        [InlineData("JOIN($.a[*], ',')", true)]
        [InlineData("JOIN($.a[*])", true)]
        [InlineData("JOIN($.a[*], $.b)", false)]
        [InlineData("LENGTH(JSON($.a))", false)]
        [InlineData("$.a LIKE $.b", false)]
        [InlineData("$.a[*] ALL IN $.a", false)]
        [InlineData("$.like", true)]
        [InlineData("$.a[*].in", true)]
        [InlineData("ALL($.a[*])", true)]
        public void Expressions_that_can_take_too_long_are_refused(string expression, bool isAllowed) =>
            (ExpressionGuardV7.FindReasonAgainst(expression) == null).Should().Be(isAllowed);
    }
}
