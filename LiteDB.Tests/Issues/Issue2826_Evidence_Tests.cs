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
            result.Errors.Should().Contain(x => x.StartsWith($"The start of data page {page.Key} is lost. "));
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
        /// An update of v4 can overwrite a document whose key it calls equal. The one with the right key is kept, and the report has the
        /// other one.
        /// </summary>
        [Fact]
        public void Two_documents_with_one_id_in_a_healthy_file_are_not_called_damage()
        {
            var first = new DateTime(2020, 10, 25, 1, 30, 0, DateTimeKind.Utc);
            var builder = new V7Builder();
            builder.Add("rows", DateRow(first, first.AddHours(1), 10), DateRow(first.AddHours(1), first.AddHours(1), 20));

            var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

            result["rows"].Should().ContainSingle().Which["data"].AsBinary.Should().HaveCount(20);
            result["_rebuild_errors"].Should().ContainSingle(x => x["document"].IsDocument).Which["document"]["data"].AsBinary.Should().HaveCount(10);
            result.Messages().Should().NotContain(x => x.Contains("damage"));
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
            result.Messages().Should().ContainSingle(x => x.StartsWith("Duplicate _id 1 "));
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

        /// <summary>
        /// v4 overwrites pages one after the other. If it stopped while it deleted a document, only one index can have it.
        /// </summary>
        [Fact]
        public void Document_that_the_id_index_does_not_have_is_reported()
        {
            var image = new V7Image(false);
            var chain = image.Chain(image.Indexes(Rows)[0]);
            // the last entry of a page can be taken away without moving others
            var deleted = chain.First(x => x.BlockPage != V7Image.None && x.Offset == image.Nodes(x.Page).Max(y => y.Offset));
            var id = image.Documents(Rows).Single(x => x.Value.Page == deleted.BlockPage && x.Value.Index == deleted.BlockIndex).Key;

            for (var level = 0; level < deleted.Levels; level++)
            {
                var previous = image.Nodes(image.UInt32(deleted.Page, deleted.PrevOffset(level))).Single(x => x.Index == image.UInt16(deleted.Page, deleted.PrevOffset(level) + 4));
                var next = image.Nodes(image.UInt32(deleted.Page, deleted.NextOffset(level))).Single(x => x.Index == image.UInt16(deleted.Page, deleted.NextOffset(level) + 4));

                image[deleted.Page].AsSpan(deleted.NextOffset(level), 6).CopyTo(image[previous.Page].AsSpan(previous.NextOffset(level)));
                image[deleted.Page].AsSpan(deleted.PrevOffset(level), 6).CopyTo(image[next.Page].AsSpan(next.PrevOffset(level)));
            }

            image.Set(deleted.Page, V7Image.ItemCount, (ushort)(image.UInt16(deleted.Page, V7Image.ItemCount) - 1));
            Array.Clear(image[deleted.Page], deleted.Offset, V7Image.PageSize - deleted.Offset);

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().BeEmpty();
            result.Errors.Should().ContainSingle().Which.Should().StartWith($"1 document(s) of collection `{Rows}` were read through another index, but the _id index does not have them").And.EndWith($"(_id {id})");
        }

        /// <summary>
        /// The pages on both sides of a lost index page still name it
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(3)]
        public void Lost_page_of_the_only_index_does_not_hide_the_others(int number)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(300, 10));
            builder.Add("others", Docs(300, 10));
            builder.Build();
            var pages = rows.GroupBy(x => x.NodePage).ToList();
            pages.Should().HaveCount(4);
            Array.Clear(builder[pages[number].Key], 0, V7Image.PageSize);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            var readable = rows.Except(pages[number]).ToList();
            result.Ids("rows").Should().Contain(readable.Select(x => x.Key.AsInt32));
            result.Ids("others").Should().BeEquivalentTo(Enumerable.Range(1, 300));
        }

        [Fact]
        public void Data_block_that_lost_its_link_is_joined_with_its_document()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(3, 9000));
            builder.Build().Set(rows[1].Page, rows[1].BlockOffset + 2, V7Image.None);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().BeEquivalentTo(new[] { 1, 2, 3 });
            result.Messages().Should().ContainSingle(x => x.Contains($"was read from extend page {rows[1].Extend}"));
        }

        [Fact]
        public void Type_of_a_short_last_extend_page_is_repaired()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(2, 4100));
            builder.Build();
            BitConverter.ToUInt16(builder[rows[0].Extend + 1], V7Image.ItemCount).Should().BeLessThan(508);
            builder[rows[0].Extend + 1][4] = 4;

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 2);
            result.Messages().Should().ContainSingle().Which.Should().Contain("its type is 4, but its content is that of type 5");
        }

        [Fact]
        public void Extend_page_without_a_back_link_is_not_reported_as_the_start_of_another_document()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(2, 9000));
            builder.Build().Set(rows[0].Extend + 1, V7Image.PrevPage, V7Image.None);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 2);
            result.Messages().Should().ContainSingle().Which.Should().Contain("has a wrong back link");
        }

        [Fact]
        public void Dates_inside_an_id_do_not_depend_on_the_time_zone()
        {
            var date = new DateTime(2024, 11, 3, 5, 30, 0, DateTimeKind.Utc);
            BsonDocument Id(DateTime value) => new BsonDocument { ["at"] = value };

            ContentReaderV7.IsEqualInV4(Id(date.AddHours(1).ToLocalTime()), Id(date)).Should().BeTrue();
            ContentReaderV7.IsEqualInV4(Id(date.AddHours(3).ToLocalTime()), Id(date)).Should().BeTrue();
            ContentReaderV7.IsEqualInV4(Id(date.AddMinutes(37).ToLocalTime()), Id(date)).Should().BeFalse();
            ContentReaderV7.IsEqualInV4(Id(date.AddHours(4).ToLocalTime()), Id(date)).Should().BeFalse();
        }

        /// <summary>
        /// v3 rounds the parts of a millisecond in its key, and v4 can write the document with a lower _id
        /// </summary>
        [Fact]
        public void Id_that_is_a_millisecond_lower_than_its_key_is_no_damage()
        {
            var date = new DateTime(2017, 5, 5, 1, 2, 3, DateTimeKind.Utc);
            var row = DateRow(date, date, 10);
            row.DateTicks = date.Ticks + 7000;
            var builder = new V7Builder();
            builder.Add("rows", row);

            var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

            result["rows"].Should().ContainSingle();
            result.Messages().Should().BeEmpty();
        }

        [Fact]
        public void Two_documents_with_one_id_do_not_end_the_upgrade_of_a_damaged_file()
        {
            var first = new DateTime(2020, 10, 25, 1, 30, 0, DateTimeKind.Utc);
            var builder = new V7Builder();
            builder.Add("rows", DateRow(first, first.AddHours(1), 10), DateRow(first.AddHours(1), first.AddHours(1), 20));
            var others = builder.Add("others", Docs(3, 10));
            builder.Build().Set(others[1].NodePage, others[1].LinkOffset + 6, Nowhere);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["rows"].Should().ContainSingle();
            result.Messages().Should().Contain(x => x.StartsWith("Duplicate _id "));
        }

        [Fact]
        public void Ids_with_one_hash_code_do_not_make_a_lookup_slow()
        {
            var ids = Enumerable.Range(0, 1000).Select(i => new Guid(i, (short)i, (short)(i >> 16), new byte[8])).Select(x => new BsonValue(x)).ToList();

            ids.Select(IdComparerV7.Instance.GetHashCode).Distinct().Should().HaveCountGreaterThan(990);
            IdComparerV7.Instance.GetHashCode(1).Should().Be(IdComparerV7.Instance.GetHashCode(1.0)).And.Be(IdComparerV7.Instance.GetHashCode(1m)).And.Be(IdComparerV7.Instance.GetHashCode(1L));
            IdComparerV7.Instance.GetHashCode(0.0).Should().Be(IdComparerV7.Instance.GetHashCode(-0.0));

            // all of these are the same double
            Enumerable.Range(0, 1000).Select(i => new BsonValue(1m + i * 0.0000000000000000000000000001m)).Select(IdComparerV7.Instance.GetHashCode).Distinct().Should().HaveCountGreaterThan(990);
            IdComparerV7.Instance.GetHashCode(long.MaxValue).Should().Be(IdComparerV7.Instance.GetHashCode((decimal)long.MaxValue)).And.Be(IdComparerV7.Instance.GetHashCode(9223372036854775807.00m));
            IdComparerV7.Instance.GetHashCode((double)(1L << 60)).Should().Be(IdComparerV7.Instance.GetHashCode(1L << 60));

            // the same value in fields with different names, and names that are equal in this version
            Enumerable.Range(0, 1000).Select(i => new BsonDocument { ["f" + i] = 1 }).Select(IdComparerV7.Instance.GetHashCode).Distinct().Should().HaveCountGreaterThan(990);
            IdComparerV7.Instance.GetHashCode(new BsonDocument { ["a"] = 1, ["b"] = 2 }).Should().Be(IdComparerV7.Instance.GetHashCode(new BsonDocument { ["B"] = 2L, ["A"] = 1.0 }));
        }

        /// <summary>
        /// A document with values that differ only in the case of their names, inside of nested documents. Built from the inside out.
        /// </summary>
        private static byte[] DeepDocument(int id, int depth)
        {
            var bytes = new List<byte>();
            var inner = new byte[] { 0x10, (byte)'a', 0, 1, 0, 0, 0, 0x10, (byte)'A', 0, 2, 0, 0, 0 };
            var length = 5 + inner.Length;

            // { d: { d: ... } } : each level has a length, a type, a name and an end
            for (var i = 1; i < depth; i++) length += 8;

            bytes.AddRange(BitConverter.GetBytes(length + 9));
            bytes.AddRange(new byte[] { 0x10, (byte)'_', (byte)'i', (byte)'d', 0 });
            bytes.AddRange(BitConverter.GetBytes(id));

            for (var i = 1; i < depth; i++)
            {
                bytes.AddRange(new byte[] { 0x03, (byte)'d', 0 });
                length -= 8;
                bytes.AddRange(BitConverter.GetBytes(length));
            }

            bytes.AddRange(inner);
            bytes.AddRange(new byte[depth]);

            return bytes.ToArray();
        }

        /// <summary>
        /// v4 has no nesting limit. No document may end the process.
        /// </summary>
        [Theory]
        [InlineData(300, true)]
        [InlineData(20_000, true)]
        [InlineData(1_500_000, false)]
        public void Deeply_nested_document_is_copied_or_reported(int depth, bool isCopied)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Enumerable.Range(1, 3).Select(i => new V7Builder.Entry { Key = i, Document = DeepDocument(i, i == 2 ? depth : 2) }).ToArray());
            builder.Build().Set(rows[2].NodePage, rows[2].LinkOffset + 6, Nowhere);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(isCopied ? new[] { 1, 2, 3 } : new[] { 1, 3 });
            result.Messages().Should().ContainSingle(x => x.StartsWith($"{(isCopied ? 3 : 2)} document(s) of collection `rows` have fields whose names differ only in case"));
            result.Messages().Count(x => x.Contains("(_id 2) at ") && x.Contains("cannot be read: Documents and arrays are nested too deeply")).Should().Be(isCopied ? 0 : 1);
        }
    }
}
