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
    /// Damage that a wrong write leaves: pages and sectors at a wrong place, an old header, and single bits
    /// </summary>
    public class Issue2826_Places_Tests
    {
        private const int HeaderCount = 101;

        private static BsonDocument[] Docs(string from, int count, int size = 1500) => Enumerable.Range(1, count)
            .Select(i => new BsonDocument { ["_id"] = i, ["from"] = from, ["data"] = new byte[size] }).ToArray();

        private static V7Builder Three(int count = 6)
        {
            var builder = new V7Builder();
            foreach (var name in new[] { "one", "two", "six" }) builder.Add(name, Docs(name, count));
            return builder.Build();
        }

        private static List<byte[]> Split(V7Builder builder)
        {
            var bytes = builder.ToArray();
            return Enumerable.Range(0, bytes.Length / V7Image.PageSize).Select(i => bytes.Skip(i * V7Image.PageSize).Take(V7Image.PageSize).ToArray()).ToList();
        }

        private static byte[] Join(IEnumerable<byte[]> pages) => pages.SelectMany(x => x).ToArray();

        private static void ShouldHaveAll(Dictionary<string, List<BsonDocument>> result, int count = 6)
        {
            foreach (var name in new[] { "one", "two", "six" })
            {
                result.Ids(name).Should().Equal(Enumerable.Range(1, count));
                result[name].Should().OnlyContain(x => x["from"] == name);
            }
        }

        [Fact]
        public void Pages_behind_an_added_page_are_read_from_their_new_place()
        {
            var pages = Split(Three());
            pages.Insert(7, new byte[V7Image.PageSize]);

            var result = Issue2826_Fixture.UpgradeAny(Join(pages));

            ShouldHaveAll(result);
            result.Messages().Should().ContainSingle().Which.Should().StartWith($"{pages.Count - 1 - 7} page(s) were read from another place").And.Contain("7 from 8, 8 from 9");
        }

        [Fact]
        public void Added_copy_of_a_later_page_loses_nothing()
        {
            var pages = Split(Three());
            pages.Insert(5, pages[9]);

            ShouldHaveAll(Issue2826_Fixture.UpgradeAny(Join(pages)));
        }

        [Fact]
        public void Added_copies_that_reach_the_old_end_lose_nothing()
        {
            var pages = Split(Three());
            pages.InsertRange(pages.Count - 6, pages.Skip(pages.Count - 8).Take(6).ToList());

            ShouldHaveAll(Issue2826_Fixture.UpgradeAny(Join(pages)));
        }

        [Fact]
        public void Pages_that_changed_their_places_in_a_circle_lose_nothing()
        {
            var pages = Split(Three());
            pages.Insert(9, pages[2]);
            pages.RemoveAt(2);

            var result = Issue2826_Fixture.UpgradeAny(Join(pages));

            ShouldHaveAll(result);
            result.Messages().Should().ContainSingle().Which.Should().StartWith("7 page(s) were read from another place");
        }

        [Fact]
        public void Missing_page_loses_only_its_own_documents()
        {
            var builder = new V7Builder();
            var rows = new[] { "one", "two", "six" }.Select(x => builder.Add(x, Docs(x, 6))).ToList();
            var pages = Split(builder.Build());
            var lost = rows[0].Where(x => x.Page == rows[0][0].Page).Select(x => x.Key.AsInt32).ToList();
            pages.RemoveAt((int)rows[0][0].Page);

            var result = Issue2826_Fixture.UpgradeAny(Join(pages));

            result.Ids("one").Should().Equal(Enumerable.Range(1, 6).Except(lost));
            result.Ids("two").Should().Equal(Enumerable.Range(1, 6));
            result.Ids("six").Should().Equal(Enumerable.Range(1, 6));
            result.Messages().Should().Contain($"Page {rows[0][0].Page} has the content of page {rows[0][0].Page + 1}, so its own content is lost");
            result.Messages().Should().ContainSingle(x => x.StartsWith($"{lost.Count} document(s) of collection `one` were not found on page {rows[0][0].Page}, because the content of page {rows[0][0].Page} is lost"));
        }

        [Fact]
        public void Exchanged_first_sectors_of_two_pages_are_not_exchanged_pages()
        {
            var builder = new V7Builder();
            var one = builder.Add("one", Docs("one", 40, 10))[0];
            var two = builder.Add("two", Docs("two", 40, 10))[0];
            builder.Build();
            Exchange(builder, one.NodePage, two.NodePage, 0);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Messages().Should().NotContain(x => x.Contains("were exchanged"));
            result.Messages().Should().Contain($"Page {one.NodePage} names itself {two.NodePage}. Its content is used only where something else confirms it");
        }

        [Fact]
        public void Entries_that_can_be_of_another_index_are_reported()
        {
            var builder = new V7Builder();
            var one = builder.Add("one", Docs("one", 40, 10))[0];
            var two = builder.Add("two", Docs("two", 70, 10))[20];
            builder.Build();

            // the entries 5 to 25 of the second index over those of the first one
            var length = 20 * 41;
            Array.Copy(builder[two.NodePage], 25 + 37 + 5 * 41, builder[one.NodePage], 25 + 37 + 10 * 41, length);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["one"].Should().OnlyContain(x => x["from"] == "one", "most entries of the second index are intact");
            result.Messages().Should().ContainSingle(x => x.StartsWith($"Index page {one.NodePage} of collection `one` has ") && x.EndsWith("Documents of `two` can be in `one`"));
        }

        private static void Exchange(V7Builder builder, uint left, uint right, int sector)
        {
            var bytes = builder[left].Skip(sector * 512).Take(512).ToArray();
            Array.Copy(builder[right], sector * 512, builder[left], sector * 512, 512);
            bytes.CopyTo(builder[right], sector * 512);
        }

        [Fact]
        public void Old_header_does_not_hide_collections_without_a_report()
        {
            var builder = Three();
            builder[0][HeaderCount] = 1;
            Array.Clear(builder[0], HeaderCount + 1 + 4 + 3 + 4, 200);
            builder.Set(0, 59, 2u);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            foreach (var name in new[] { "two", "six" }) result.Messages().Should().Contain(x => x.Contains($"is that of a collection `{name}`. It was not read."));
        }

        [Fact]
        public void Collections_are_found_without_any_entry_in_the_header()
        {
            var builder = Three();
            Array.Clear(builder[0], HeaderCount, 200);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            ShouldHaveAll(result);
            result.Messages().Should().HaveCount(3).And.OnlyContain(x => x.Contains("no intact entry of the header leads to it"));
        }

        [Fact]
        public void Too_high_number_of_collections_gives_one_report()
        {
            var builder = Three();
            builder[0][HeaderCount] = 250;

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            ShouldHaveAll(result);
            result.Messages().Should().ContainSingle(x => x.StartsWith("Collection `` cannot be read")).Which.Should().EndWith("The header has 247 entries like this");
        }

        [Theory]
        [InlineData(65)]
        [InlineData(85)]
        public void Damaged_password_values_of_a_plain_file_are_reported(int offset)
        {
            var builder = Three();
            builder[0][offset] = 4;

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            ShouldHaveAll(result);
            result.Messages().Should().ContainSingle().Which.Should().Contain("The file was read without a password");
        }

        [Fact]
        public void Page_with_the_name_of_another_collection_is_read_by_the_header()
        {
            var builder = Three();
            "two".Select(x => (byte)x).ToArray().CopyTo(builder[builder.CollectionPage(0)], 29);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            ShouldHaveAll(result);
            result.Messages().Should().ContainSingle().Which.Should().EndWith("It was copied as `one`");
        }

        [Fact]
        public void Name_that_changed_only_its_case_is_reported()
        {
            var builder = Three();
            builder[0][HeaderCount + 1 + 4] = (byte)'O';

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Messages().Should().ContainSingle().Which.Should().StartWith("The header names a collection `One`, but its page 2 names it `one`");
        }

        [Fact]
        public void Damaged_mark_of_a_unique_index_is_reported()
        {
            var image = new V7Image(false);
            var index = image.Indexes("strings")[1];
            image[image.CollectionPage("strings")][index.UniqueOffset] = 0x80;

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().BeEmpty();
            result.Errors.Should().ContainSingle().Which.Should().Contain("was created without a check for unique keys");
        }

        [Fact]
        public void Documents_behind_a_damaged_part_of_a_data_page_are_read()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs("rows", 12, 100));
            builder.Build();
            for (var i = 0; i < 16; i++) builder[rows[3].Page][rows[3].BlockOffset + i] = (byte)(0xA0 + i);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 2, 3, 5, 6, 7, 8, 9, 10, 11, 12);
            result.Messages().Should().ContainSingle(x => x.StartsWith($"Data page {rows[3].Page} is damaged behind document ") && x.EndsWith("The last 8 document(s) of the page start behind the damage"));
        }

        /// <summary>
        /// v3 keeps parts of a millisecond in the key and rounds the _id. v4 cuts the key when it writes the page again.
        /// </summary>
        [Fact]
        public void Date_keys_that_v4_cut_lead_to_their_documents()
        {
            var start = new DateTime(2017, 5, 5, 10, 0, 0, DateTimeKind.Utc);
            // the parts are 0.7, 0.6, 0.5, ... so many ids are the key of the next entry
            var entries = Enumerable.Range(0, 200).Select(i => i + (i % 10 < 8 ? 0.7 : 0.2)).Select(ms => new V7Builder.Entry
            {
                Key = start.AddMilliseconds(Math.Floor(ms)),
                DateTicks = start.AddMilliseconds(Math.Floor(ms)).Ticks,
                Document = BsonSerializer.Serialize(new BsonDocument { ["_id"] = start.AddMilliseconds(Math.Round(ms)), ["from"] = "rows" })
            }).GroupBy(x => BsonSerializer.Deserialize(x.Document)["_id"]).Select(x => x.First()).ToArray();
            var builder = new V7Builder();
            builder.Add("rows", entries);

            var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

            result["rows"].Should().HaveCount(entries.Length);
            result.Messages().Should().BeEmpty();
        }

        [Fact]
        public void Index_page_with_two_damages_is_repaired_if_one_is_in_a_link_that_is_not_needed()
        {
            var image = new V7Image(false);
            var page = image.Indexes("integers")[0].HeadPage;
            var high = image.Nodes(page).First(x => x.Levels > 1);
            var other = image.Nodes(page).Last(x => x.Offset != high.Offset);
            image.Set(page, high.NextOffset(1), 0xFFFFFF03u);
            image.Set(page, other.Offset + 16, (ushort)205);

            var repair = PageRepairV7.Find(image[page], image.PageCount);

            repair.Should().NotBeNull();
            repair.Message.Should().Contain("is 205 instead of 4");
        }

        [Fact]
        public void Damaged_part_of_an_index_or_data_page_is_named()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs("rows", 12, 100));
            var other = builder.Add("other", Docs("other", 12, 100));
            builder.Build();
            for (var i = 0; i < 60; i++) builder[rows[5].NodePage][rows[5].LinkOffset - 23 + i] = 0xEE;
            builder.Set(other[0].Page, V7Image.ItemCount, (ushort)20);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("other").Should().Equal(Enumerable.Range(1, 12));
            result.Messages().Should().ContainSingle(x => x.StartsWith($"Index page {rows[5].NodePage} is damaged behind entry "));
            result.Messages().Should().ContainSingle(x => x.StartsWith($"Data page {other[0].Page} is damaged behind document 12 of 20: only zeros follow"));
            result.Messages().Should().NotContain(x => x.Contains("was repaired"));
        }

        [Fact]
        public void Page_of_an_unknown_type_is_named()
        {
            var builder = new V7Builder();
            var row = builder.Add("rows", Docs("rows", 1, 100))[0];
            builder.Build();
            for (var i = 4; i < V7Image.PageSize; i++) builder[row.Page][i] = 0x4D;

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Messages().Should().ContainSingle(x => x == $"Page {row.Page} cannot be read: it has the unknown type 77");
        }

        [Fact]
        public void Single_bits_of_the_length_of_a_large_document_lose_nothing()
        {
            var builder = new V7Builder();
            var row = builder.Add("rows", Docs("rows", 1, 9000))[0];
            builder.Build();

            for (var bit = 0; bit < 32; bit++)
            {
                builder[row.Extend][25 + bit / 8] ^= (byte)(1 << (bit % 8));

                var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

                result["rows"].Should().ContainSingle("bit {0}", bit).Which["data"].AsBinary.Should().HaveCount(9000);
                result.Messages().Should().ContainSingle().Which.Should().EndWith($"instead of {row.Document.Length} bytes as its length");

                builder[row.Extend][25 + bit / 8] ^= (byte)(1 << (bit % 8));
            }
        }

        /// <summary>Each single bit of the collection page and of the frame of index and data pages</summary>
        [Theory]
        [InlineData("collection")]
        [InlineData("index")]
        [InlineData("data")]
        public void Single_bits_lose_no_document(string kind)
        {
            var builder = new V7Builder();
            var one = builder.Add("one", Docs("one", 8, 40));
            var two = builder.Add("two", Docs("two", 8, 40));
            builder.Build();
            var bytes = builder.ToArray();
            var ranges = new List<(int Start, int Length)>();

            if (kind == "collection") ranges.Add(((int)builder.CollectionPage(0) * V7Image.PageSize, 25 + 7 + 12 + 24 + 21 * 3));
            else
            {
                ranges.Add(((int)(kind == "index" ? one[0].NodePage : one[0].Page) * V7Image.PageSize, 25));
                foreach (var row in one) ranges.Add(kind == "index" ? ((int)row.NodePage * V7Image.PageSize + row.LinkOffset - 23, 41) : ((int)row.Page * V7Image.PageSize + row.BlockOffset, 8));
            }

            foreach (var position in ranges.SelectMany(x => Enumerable.Range(x.Start, x.Length)))
            {
                for (var bit = 0; bit < 8; bit++)
                {
                    bytes[position] ^= (byte)(1 << bit);

                    var errors = new List<FileReaderError>();
                    using (var reader = new FileReaderV7(new EngineSettings { DataStream = new MemoryStream(bytes) }, errors))
                    {
                        reader.Open();
                        var docs = reader.GetCollections().ToDictionary(x => x, x => reader.GetDocuments(x).ToList());
                        var context = $"bit {bit} at {position / V7Image.PageSize}+{position % V7Image.PageSize}: {string.Join(" | ", errors.Select(x => x.Message))}";

                        foreach (var name in new[] { "one", "two" }) docs[name].Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(Enumerable.Range(1, 8), context);
                        docs["two"].Should().HaveCount(8, context).And.OnlyContain(x => x["from"] == "two", context);
                        docs["one"].Should().HaveCount(8, context).And.OnlyContain(x => x["from"] == "one", context);
                    }

                    bytes[position] ^= (byte)(1 << bit);
                }
            }

            two.Should().HaveCount(8);
        }
    }
}
