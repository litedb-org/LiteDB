using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Values that v4 writes twice, so that the second one tells what a damaged one was
    /// </summary>
    public class Issue2826_Evidence_Tests
    {
        private const string Rows = "integers";
        private const uint Nowhere = 1_000_000u;

        private static BsonDocument[] Docs(int count, int size, string text = null) => Enumerable.Range(1, count)
            .Select(i => new BsonDocument { ["_id"] = i, ["data"] = new byte[size], ["text"] = text ?? "" }).ToArray();

        /// <summary>
        /// v4 stopped while it overwrote pages. Returns the original pages, sorted as v4 does it.
        /// </summary>
        private static List<byte[]> Interrupt(V7Image image, bool hasFlag)
        {
            var row = image.Documents(Rows)[117];
            var entry = image.Chain(image.Indexes(Rows)[0])[3];
            var pages = new[] { entry.Page, row.Extend, row.Page, 0u }.Distinct().OrderByDescending(x => x).ToList();
            var journal = pages.Select(x => image[x].ToArray()).ToList();

            if (hasFlag) image[0][V7Image.PageSize - 1] = 1;
            Array.Clear(image[entry.Page], 0, V7Image.PageSize);
            Array.Clear(image[row.Page], 100, 3000);

            return journal;
        }

        [Theory]
        [InlineData("empty", false)]
        [InlineData("empty", true)]
        [InlineData("wrong id", false)]
        [InlineData("too high id", false)]
        [InlineData("cut", false)]
        [InlineData("cut", true)]
        [InlineData("missing", false)]
        public void Damaged_copy_in_the_journal_is_reported(string damage, bool encrypted)
        {
            var image = new V7Image(encrypted);
            var journal = Interrupt(image, true);
            var place = image.PageCount + 1;

            if (damage == "empty") Array.Clear(journal[1], 0, V7Image.PageSize);
            if (damage == "wrong id") BitConverter.GetBytes(2u).CopyTo(journal[1], 0);
            if (damage == "too high id") BitConverter.GetBytes(Nowhere).CopyTo(journal[1], 0);
            if (damage == "cut") journal.RemoveRange(2, journal.Count - 2);
            if (damage == "missing") journal.Clear();

            var result = Issue2826_Fixture.Upgrade(image, bytes: image.ToArray(journal.ToArray()));

            result.Errors.Should().ContainSingle(x => x.StartsWith("A write of v4 did not finish"))
                .Which.Should().Contain(damage == "cut" || damage == "missing" ? "the last ones are missing" : $"1 of them cannot be used, at {place}");
        }

        /// <summary>
        /// 4.1.4 writes the pages in any order, so the header with the flag can be the last one
        /// </summary>
        [Theory]
        [InlineData(false, 0)]
        [InlineData(true, 0)]
        [InlineData(false, 3)]
        [InlineData(false, 4)]
        public void Write_that_did_not_get_to_the_header_is_undone(bool encrypted, int newPages)
        {
            var image = new V7Image(encrypted);
            var journal = Interrupt(image, false);

            // the write adds pages, so its journal starts behind them
            for (var i = 0; i < newPages; i++) journal.Insert(0, new byte[V7Image.PageSize]);
            if (newPages > 0) BitConverter.GetBytes(image.PageCount).CopyTo(journal[0], 0);

            // the rest of an older journal, which also ends with the header
            if (newPages == 4)
            {
                Array.Copy(journal[newPages], 0, journal[1], 0, 25);
                journal[2] = image[0].ToArray();
            }

            var result = Issue2826_Fixture.Upgrade(image, bytes: image.ToArray(journal.ToArray()));

            result.Lost.Should().BeEmpty();
            result.Errors.Should().BeEmpty();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Documents_behind_a_lost_start_of_a_data_page_are_read(bool encrypted)
        {
            var image = new V7Image(encrypted);
            var page = image.Documents(Rows).Values.GroupBy(x => x.Page).First(x => x.Count(y => y.DataOffset > 600) > 2);
            var lost = image.Documents(Rows).Where(x => x.Value.Page == page.Key && x.Value.DataOffset - 8 < 512).Select(x => Rows + "/" + x.Key);
            var bytes = image.ToArray();
            Array.Clear(bytes, (int)page.Key * V7Image.PageSize, 512);

            var result = Issue2826_Fixture.Upgrade(image, bytes: bytes);

            result.Lost.Should().BeEquivalentTo(lost).And.NotBeEmpty();
            result.Errors.Should().Contain(x => x.StartsWith($"Data page {page.Key} is damaged behind document 0 of 0: its start is lost. The last "));
        }

        [Theory]
        [InlineData(0u)]
        [InlineData(1u)]
        public void Back_link_to_a_page_that_is_never_an_extend_page_loses_nothing(uint named)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(2, 9000));
            builder.Build().Set(rows[0].Extend + 1, V7Image.PrevPage, named);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 2);
            result.Messages().Should().ContainSingle().Which.Should().Contain($"has a wrong back link to page {named}");
        }

        /// <summary>
        /// Two pages lead to the same one, and either can be the damaged one
        /// </summary>
        [Fact]
        public void Extend_page_that_another_page_leads_to_is_not_taken()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(3, 9000));
            builder.Build();
            builder.Set(rows[0].Extend, V7Image.NextPage, Nowhere);
            Array.Clear(builder[rows[0].Extend + 1], 0, V7Image.PageSize);
            builder.Set(rows[1].Extend + 1, V7Image.PrevPage, rows[0].Extend);

            Issue2826_Fixture.UpgradeAny(builder.ToArray()).Ids("rows").Should().NotContain(1).And.Contain(3);
        }

        [Fact]
        public void Type_of_an_extend_page_that_is_not_full_is_repaired()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(2, 9000));
            var page = builder.Build().CollectionPage(0) + 3;
            BitConverter.ToUInt16(builder[page], V7Image.ItemCount).Should().BeInRange(509, 4070);
            builder[page][4] = 4;

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 2);
            result.Messages().Should().ContainSingle().Which.Should().Contain("its type is 4, but its content is that of type 5");
        }

        /// <summary>
        /// The last bytes of a document can look like a block that names an extend page
        /// </summary>
        [Fact]
        public void End_of_a_document_is_not_listed_as_another_document()
        {
            for (var length = 1; length < 12; length++)
            {
                var builder = new V7Builder();
                var rows = builder.Add("rows", Docs(9, 200, new string('x', length)));
                builder.Build();
                for (var i = 0; i < 16; i++) builder[rows[3].Page][rows[3].BlockOffset + i] = (byte)(0xA0 + i);

                var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

                result.Ids("rows").Should().Equal(1, 2, 3, 5, 6, 7, 8, 9);
                result.Messages().Should().NotContain(x => x.Contains("no index of a known collection"));
                result.Messages().Should().ContainSingle(x => x.EndsWith("The last 5 document(s) of the page start behind the damage"));
            }
        }

        private static V7Builder.Entry DateRow(DateTime key, DateTime id, int size) => new V7Builder.Entry
        {
            Key = key,
            DateTicks = key.Ticks,
            Document = BsonSerializer.Serialize(new BsonDocument { ["_id"] = id, ["data"] = new byte[size] })
        };

        [Theory]
        [InlineData("cut", 9000)]
        [InlineData("repeated hour", 9000)]
        [InlineData("cut", 3000)]
        [InlineData("repeated hour", 3000)]
        public void Damage_elsewhere_is_no_doubt_about_keys_that_v4_changed(string change, int size)
        {
            var start = new DateTime(2020, 10, 25, 1, 30, 0, DateTimeKind.Utc);
            var difference = change == "cut" ? TimeSpan.FromMilliseconds(1) : TimeSpan.FromHours(1);
            var builder = new V7Builder();
            // each document is alone on its page or has extend pages
            builder.Add("rows", Enumerable.Range(0, 5).Select(i => DateRow(start.AddDays(i), start.AddDays(i) + difference, size)).ToArray());
            var others = builder.Add("others", Docs(3, 9000));
            builder.Build();
            // a page that nothing uses, and a link in another index
            builder.Set(others[1].Extend + 1, 0, Nowhere);
            builder.Set(others[2].NodePage, others[2].LinkOffset + 6, Nowhere);

            Issue2826_Fixture.UpgradeAny(builder.ToArray())["rows"].Select(x => x["_id"].AsDateTime.ToUniversalTime())
                .Should().BeEquivalentTo(Enumerable.Range(0, 5).Select(i => start.AddDays(i) + difference));
        }

        /// <summary>
        /// An update of v4 can overwrite a document whose key it calls equal. The user must decide which one to keep.
        /// </summary>
        [Fact]
        public void Two_documents_with_one_id_in_a_healthy_file_are_not_called_damage()
        {
            var first = new DateTime(2020, 10, 25, 1, 30, 0, DateTimeKind.Utc);
            var builder = new V7Builder();
            builder.Add("rows", DateRow(first, first.AddHours(1), 10), DateRow(first.AddHours(1), first.AddHours(1), 20));
            var bytes = builder.Build().ToArray();

            var upgrade = () => Issue2826_Fixture.UpgradeAny(bytes);

            upgrade.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
        }

        [Fact]
        public void Second_document_with_one_id_in_a_damaged_file_is_reported()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Enumerable.Range(1, 5).Select(i => new V7Builder.Entry
            {
                Key = i == 2 ? 1 : i,
                Document = BsonSerializer.Serialize(new BsonDocument { ["_id"] = i == 2 ? 1 : i, ["number"] = i })
            }).ToArray());
            builder.Build().Set(rows[3].NodePage, rows[3].LinkOffset + 6, Nowhere);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["rows"].Select(x => x["number"].AsInt32).Should().Equal(1, 3, 4, 5);
            result.Messages().Should().ContainSingle(x => x.Contains("a document with this _id was already read"));
            result.Messages().Should().NotContain(x => x.Contains("no index of a known collection"));
        }

        [Fact]
        public void Index_page_without_right_links_is_read()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(300, 10));
            builder.Build();
            var page = rows.GroupBy(x => x.NodePage).Skip(1).First();
            page.Key.Should().NotBe(rows.Last().NodePage);
            // the pages on both sides still lead to it, but it does not lead back
            builder.Set(page.Key, page.First().LinkOffset + 6, Nowhere);
            builder.Set(page.Key, page.Last().LinkOffset + 12, Nowhere);

            Issue2826_Fixture.UpgradeAny(builder.ToArray()).Ids("rows").Should().BeEquivalentTo(Enumerable.Range(1, 300));
        }

        [Fact]
        public void First_entry_of_an_index_with_a_damaged_address_is_no_lost_document()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(3, 10));
            builder.Build();
            // the first entry has an empty key
            builder.Set(rows[0].NodePage, 25 + 16 + 2 + 1, 0u);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 2, 3);
            result.Messages().Should().NotContain(x => x.Contains("document"));
        }
    }
}
