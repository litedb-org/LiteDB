using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Damage in two or three places, or a value that looks right by chance. No document may arrive with bytes of another
    /// one or in another collection, and an intact file must keep all definitions.
    /// </summary>
    public class Issue2826_Combined_Tests
    {
        private const string Rows = "integers";
        private const uint Nowhere = 1_000_000u;

        private static BsonDocument[] Documents(string from, int count, int size = 0) => Issue2826_Confirmation_Tests.Documents(from, count, size);

        /// <summary>Each document is filled with its own byte</summary>
        private static BsonDocument[] Filled(int count, int size, byte first) => Enumerable.Range(1, count)
            .Select(i => new BsonDocument { ["_id"] = i, ["data"] = Enumerable.Repeat((byte)(first + i), size).ToArray() }).ToArray();

        private static void AssertOwnBytes(List<BsonDocument> docs, byte first)
        {
            foreach (var doc in docs) doc["data"].AsBinary.Should().OnlyContain(x => x == (byte)(first + doc["_id"].AsInt32));
        }

        private static V7Image.Node Entry(V7Image image, int index, V7Image.Block block) =>
            image.Chain(image.Indexes(Rows)[index]).Single(x => x.BlockPage == block.Page && x.BlockIndex == block.Index);

        private static void Link(V7Image image, V7Image.Node entry, uint page, ushort index)
        {
            image.Set(entry.Page, entry.DataBlockOffset, page);
            image.Set(entry.Page, entry.DataBlockOffset + 4, index);
        }

        private static int IndexOffset(string collection) => 25 + 4 + collection.Length + 8 + 4 + 4 + 3 + 1;

        [Theory]
        [InlineData("middle of another document", true)]
        [InlineData("middle of another document that is cut", true)]
        [InlineData("middle of another document that lost its start", true)]
        [InlineData("start of another document", true)]
        [InlineData("start of another document that lost its data page", true)]
        [InlineData("middle of another document", false)]
        [InlineData("middle of another document that is cut", false)]
        [InlineData("middle of another document that lost its start", false)]
        [InlineData("start of another document", false)]
        [InlineData("start of another document that lost its data page", false)]
        public void Extend_link_never_mixes_documents_of_equal_length(string damage, bool hasBackLink)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Filled(3, 9000, 0));
            // zeros in the target, so that the mixed document is valid BSON
            var others = builder.Add("others", Enumerable.Range(1, 3).Select(i => new BsonDocument { ["_id"] = i + 10, ["data"] = new byte[9000] }).ToArray());
            builder.Build();
            var target = damage.StartsWith("start") ? others[1].Extend : others[1].Extend + 1;
            builder.Set(rows[0].Extend, V7Image.NextPage, target);
            // the right page still names the page before it, or not
            if (hasBackLink == false) builder.Set(rows[0].Extend + 1, V7Image.PrevPage, 2u);
            if (damage.EndsWith("cut")) builder.Set(others[1].Extend, V7Image.NextPage, V7Image.None);
            if (damage.EndsWith("lost its start")) Array.Clear(builder[others[1].Extend], 0, V7Image.PageSize);
            if (damage.EndsWith("data page")) Array.Clear(builder[others[1].Page], 0, V7Image.PageSize);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            AssertOwnBytes(result["rows"], 0);
            result.Ids("rows").Should().Equal(hasBackLink ? new[] { 1, 2, 3 } : new[] { 2, 3 });
            result.Messages().Should().Contain(x => x.Contains("(_id 1)") && x.Contains(hasBackLink ? $"wrong link to page {target} instead of {rows[0].Extend + 1}" : $"extend page {target} "));
        }

        [Fact]
        public void Entry_of_another_index_does_not_copy_a_document_of_another_collection()
        {
            var image = new V7Image(false);
            var rows = image.Documents(Rows);
            var other = image.Documents("strings")[5];
            Link(image, Entry(image, 0, rows[7]), Nowhere, 0);
            Link(image, Entry(image, 1, rows[20]), other.Page, other.Index);

            Issue2826_Fixture.Read(image).Lost.Should().BeEmpty();
        }

        [Fact]
        public void Entry_of_another_index_does_not_copy_from_a_page_in_a_wrong_place()
        {
            var image = new V7Image(false);
            var others = image.Documents("strings").Values.Where(x => x.Extend == V7Image.None).ToLookup(x => x.Index);
            var page = image.Documents(Rows).Values.GroupBy(x => x.Page).First(x => x.Count() > 2);
            var entry = Entry(image, 0, page.First());
            image[others[page.First().Index].First().Page].CopyTo(image[page.Key], 0);
            Link(image, entry, Nowhere, 0);

            // the fixture fails if a document arrives in a wrong collection
            Issue2826_Fixture.Read(image).Lost.Should().HaveCount(page.Count());
        }

        [Fact]
        public void Entry_of_another_index_does_not_copy_the_extend_pages_of_another_collection()
        {
            var image = new V7Image(false);
            var block = image.Documents(Rows)[117];
            var entry = Entry(image, 0, block);
            image.Set(block.Page, block.ExtendOffset, image.Documents("strings")[117].Extend);
            Link(image, entry, Nowhere, 0);

            Issue2826_Fixture.Read(image).Lost.Should().Equal(Rows + "/117");
        }

        [Theory]
        [InlineData("lost collection")]
        [InlineData("lost index")]
        public void Entry_does_not_copy_the_only_document_of_a_collection_that_is_lost(string damage)
        {
            var builder = new V7Builder();
            var first = builder.Add("first", Documents("first", 10));
            var second = builder.Add("second", new BsonDocument { ["_id"] = 77, ["from"] = "second" });
            builder.Build().Relink(first[4], second[0]);
            var page = builder.CollectionPage(1);
            if (damage == "lost collection") Array.Clear(builder[page], 0, V7Image.PageSize);
            builder.Set(page, IndexOffset("second"), Nowhere);
            builder.Set(page, IndexOffset("second") + 6, Nowhere);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["first"].Should().HaveCount(10).And.OnlyContain(x => x["from"] == "first");
            result.Messages().Should().Contain(x => x.Contains($"{second[0].Address} (_id 77)"));
        }

        [Fact]
        public void Block_does_not_copy_the_extend_pages_of_a_document_that_lost_its_data_page()
        {
            var builder = new V7Builder();
            var first = builder.Add("first", Documents("first", 3, 9000));
            var second = builder.Add("second", Documents("second", 3, 9000));
            builder.Build().Set(first[1].Page, first[1].BlockOffset + 2, second[2].Extend);
            Array.Clear(builder[second[0].Page], 0, V7Image.PageSize);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["first"].Should().OnlyContain(x => x["from"] == "first");
            result.Ids("first").Should().Equal(1, 3);
        }

        [Fact]
        public void Extend_pages_of_a_lost_collection_with_the_same_id_are_reported()
        {
            var builder = new V7Builder();
            var first = builder.Add("first", Documents("first", 3, 9000));
            var second = builder.Add("second", Documents("second", 3, 9000));
            builder.Build().Set(first[1].Page, first[1].BlockOffset + 2, second[1].Extend);
            Array.Clear(builder[builder.CollectionPage(1)], 0, V7Image.PageSize);

            Issue2826_Fixture.UpgradeAny(builder.ToArray()).Messages().Should()
                .Contain(x => x.Contains($"The document at {first[1].Address} was read, but the document at {second[1].Address} has the same extend page"));
        }

        [Theory]
        [InlineData("same head and tail")]
        [InlineData("same head, other tail lost")]
        public void Two_collections_with_the_same_index_do_not_share_documents(string damage)
        {
            var builder = new V7Builder();
            builder.Add("first", Documents("first", 10));
            var second = builder.Add("second", Documents("second", 10));
            builder.Build();
            var target = builder[builder.CollectionPage(1)];
            Array.Copy(target, IndexOffset("second"), builder[builder.CollectionPage(0)], IndexOffset("first"), damage == "same head and tail" ? 12 : 6);
            if (damage != "same head and tail") builder.Set(builder.CollectionPage(1), IndexOffset("second") + 6, Nowhere);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["first"].All(x => x["from"] == "first").Should().BeTrue();
            result["second"].All(x => x["from"] == "second").Should().BeTrue();
            foreach (var row in second.Skip(result["second"].Count)) result.Messages().Should().Contain(x => x.Contains($" {row.Address} "));
        }

        /// <summary>
        /// The start of one collection page is written over that of another one. The other one still has the right number and name.
        /// </summary>
        [Theory]
        [InlineData(0, 1)]
        [InlineData(1, 0)]
        public void Copied_start_of_a_collection_page_does_not_move_documents(int source, int target)
        {
            var names = new[] { "one", "two" };
            var builder = new V7Builder();
            var entries = names.Select(x => builder.Add(x, Documents(x, 10))).ToList();
            builder.Build();
            Array.Copy(builder[builder.CollectionPage(source)], 0, builder[builder.CollectionPage(target)], 0, 256);
            // the rest of the page is different, so it is not a copy of the other one
            builder[builder.CollectionPage(target)][379] ^= 1;

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result[names[source]].Select(x => x["from"].AsString).Should().HaveCount(10).And.OnlyContain(x => x == names[source]);
            result[names[target]].Should().BeEmpty();
            foreach (var row in entries[target]) result.Messages().Should().Contain(x => x.Contains($" {row.Address} "));
        }

        [Fact]
        public void Two_large_documents_with_the_same_id_are_both_reported_when_nothing_tells_them_apart()
        {
            var builder = new V7Builder();
            var first = builder.Add("first", Documents("first", 5, 2500));
            var second = builder.Add("second", Documents("second", 5, 2500));
            builder.Build().Relink(first[2], second[2]);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("second").Should().Equal(1, 2, 3, 4, 5);
            result.Messages().Count(x => x.Contains($"The document at {second[2].Address} (_id 3) was read, but entries of several collections")).Should().Be(2);
            result.Messages().Should().Contain(x => x.Contains($"{first[2].Address} (_id 3)"));
        }

        [Fact]
        public void Every_wrong_key_keeps_all_documents()
        {
            for (var row = 0; row < 8; row++)
            for (var key = 0; key < 10; key++)
            {
                var builder = new V7Builder();
                var rows = builder.Add("rows", Documents("rows", 8));
                builder.Build().Set(rows[row].NodePage, rows[row].LinkOffset - 4, (uint)key);

                Issue2826_Fixture.UpgradeAny(builder.ToArray()).Ids("rows").Should().BeEquivalentTo(Enumerable.Range(1, 8), "key {0} of document {1}", key, row + 1);
            }
        }

        [Theory]
        [InlineData(5, false)]
        [InlineData(99, true)]
        public void Damaged_id_in_a_document_does_not_end_the_upgrade(int id, bool isRead)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Documents("rows", 5));
            // the document starts with its length and the name of the _id
            builder.Build().Set(rows[2].Page, rows[2].BlockOffset + 8 + 4 + 5, (uint)id);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().BeEquivalentTo(isRead ? new[] { 1, 2, 4, 5, 99 } : new[] { 1, 2, 4, 5 });
            result.Messages().Should().Contain(x => x.Contains("(_id 3)") && x.Contains($"_id {(isRead ? "" : "is ")}{id}"));
        }

        [Fact]
        public void Two_equal_entries_give_one_document()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Documents("rows", 10));
            builder.Build().Set(rows[2].NodePage, rows[2].LinkOffset - 4, 1u);
            builder.Relink(rows[2], rows[0]);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().BeEquivalentTo(Enumerable.Range(1, 10));
            result.Messages().Should().ContainSingle().Which.Should().Contain($"{rows[2].Address} (_id 3) was read, although no index leads to it");
        }

        [Fact]
        public void Wrong_count_does_not_hide_a_loss()
        {
            var image = new V7Image(false);
            Link(image, Entry(image, 0, image.Documents(Rows)[7]), Nowhere, 0);
            image.Set(image.CollectionPage(Rows), 25 + 4 + Rows.Length, (uint)Corpus.Count - 1);

            Issue2826_Fixture.Read(image).Lost.Should().BeEmpty();
        }

        [Fact]
        public void Wrong_count_alone_is_reported()
        {
            var builder = new V7Builder();
            builder.Add("rows", Documents("rows", 3));
            builder.Build().Set(builder.CollectionPage(0), 25 + 4 + 4, 500u);

            Issue2826_Fixture.UpgradeAny(builder.ToArray()).Messages().Should().Equal("v4 counted 500 documents in collection `rows`, and 3 were read");
        }

        [Fact]
        public void Damaged_name_length_in_the_header_keeps_the_collections()
        {
            var image = new V7Image(false);
            image.Set(0, image.HeaderEntry("strings") - "strings".Length - 4, Nowhere);

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().BeEmpty();
            result.Errors.Should().Contain(x => x.StartsWith("The list of collections is damaged behind entry"));
        }

        [Fact]
        public void Damaged_index_list_keeps_the_documents()
        {
            var image = new V7Image(false);
            image.Set(image.CollectionPage(Rows), image.Indexes(Rows)[2].NameOffset - 4, Nowhere);

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().BeEmpty();
            result.Errors.Should().ContainSingle().Which.Should().Contain("was repaired: the length of its index name is 1000000 instead of ");
        }

        [Theory]
        [InlineData('2')]
        [InlineData('-')]
        public void Header_name_that_v5_refuses_is_taken_from_the_page(char first)
        {
            var image = new V7Image(false);
            image[0][image.HeaderEntry(Rows) - Rows.Length] = (byte)first;

            Issue2826_Fixture.Upgrade(image).Lost.Should().BeEmpty();
        }

        [Fact]
        public void Damaged_name_and_lost_page_do_not_end_the_upgrade()
        {
            var image = new V7Image(false);
            var page = image.CollectionPage(Rows);
            image[0][image.HeaderEntry(Rows) - 1] = 1;
            Array.Clear(image[page], 0, V7Image.PageSize);

            Issue2826_Fixture.Upgrade(image).Lost.Should().HaveCount(Corpus.Count);
        }

        [Fact]
        public void Bytes_behind_a_document_are_reported()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Documents("rows", 3, 50));
            builder.Build();
            var length = BitConverter.ToUInt16(builder[rows[2].Page], rows[2].BlockOffset + 6);
            builder.Set(rows[2].Page, rows[2].BlockOffset + 6, (ushort)(length + 3));

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 2, 3);
            result.Messages().Should().ContainSingle().Which.Should().Contain("was repaired: the length of document 3 of 3 is ");
        }

        [Fact]
        public void Long_texts_are_cut_without_breaking_a_character()
        {
            // the hundredth character of the _id is the first half of an emoji
            var ids = new[] { new string('x', 99) + "\U0001F600" + new string('y', 20), new string('x', 98) + "\U0001F600" };
            var builder = new V7Builder();
            var rows = builder.Add("rows", ids.Select(x => new BsonDocument { ["_id"] = x }).ToArray());
            Array.Clear(builder.Build()[rows[0].Page], 0, V7Image.PageSize);

            Issue2826_Fixture.UpgradeAny(builder.ToArray()).Messages().Should().Contain(x => x.Contains(ids[1]) && x.Contains(new string('x', 99) + "..."));
        }

        [Theory]
        [InlineData("abcdefghijabcdefghijabcdefghijabcdefghij=$.data", "abcdefghijabcdefghijabcdefghijab", "$.data", null)]
        [InlineData("tags=$.tags[*]", "tags", "$.tags[*]", null)]
        [InlineData("data", "data", "$.data", null)]
        [InlineData("x=1", null, null, "cannot be indexed")]
        [InlineData("é=$.data", "index", "$.data", "Index `é` of collection `rows` has the name `index`")]
        [InlineData("x=IS_MATCH($.from, 'a')", null, null, "v4 does not have its function")]
        [InlineData("x=LPAD($.from, 1900000000, 'b')", null, null, "is not a plain number")]
        [InlineData("x=LPAD($.from, 9*999*999*99, 'b')", null, null, "is not a plain number")]
        [InlineData("x=COUNT(MAP($.tags[*]=>@+@))", null, null, "v4 does not have its function")]
        [InlineData("x=LPAD($.f2020, 10, '0')", "x", "LPAD($.f2020,10,\"0\")", null)]
        [InlineData("x=LOWER($.from)+'match (x)'", "x", "LOWER($.from)+\"match (x)\"", null)]
        public void Index_definitions(string definition, string name, string expression, string error)
        {
            var builder = new V7Builder { SecondIndex = definition };
            builder.Add("rows", Documents("rows", 3));
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "litedb-2826-" + Guid.NewGuid().ToString("n")));
            try
            {
                var path = Path.Combine(directory.FullName, "old.db");
                File.WriteAllBytes(path, builder.Build().ToArray());
                using (var db = new LiteDatabase(new ConnectionString { Filename = path, Upgrade = true }))
                {
                    var index = db.GetCollection("$indexes").FindAll().ToList().SingleOrDefault(x => x["collection"] == "rows" && x["name"] != "_id");
                    var errors = db.GetCollection("_rebuild_errors").FindAll().Select(x => x["message"].AsString).ToList();

                    if (error != null) errors.Should().ContainSingle().Which.Should().Contain(error);
                    else errors.Should().BeEmpty();

                    (index?["name"].AsString).Should().Be(name);
                    (index?["expression"].AsString).Should().Be(expression);
                }
            }
            finally
            {
                directory.Delete(true);
            }
        }
    }
}
