using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Documents whose data block or index entry lost the link to them, and what the upgrade remembers of the entries
    /// </summary>
    [Collection(nameof(Issue2823_Tests))]
    public class Issue2823_Starts_Tests
    {
        private const uint NO_PAGE = 0xFFFFFF;

        /// <summary>
        /// The last extend page of document 9 has the type of a data page, and its bytes look like a block with document 1. An
        /// entry leads there before document 9 shows what the page is.
        /// </summary>
        [Fact]
        public void Entry_that_leads_to_an_extend_page_does_not_end_the_upgrade()
        {
            var inner = BsonSerializer.Serialize(Document(1, "inner", 60));
            var block = BitConverter.GetBytes((ushort)0).Concat(BitConverter.GetBytes(uint.MaxValue)).Concat(BitConverter.GetBytes((ushort)inner.Length)).Concat(inner).ToArray();
            byte[] Large(int size) => BsonSerializer.Serialize(new BsonDocument { ["_id"] = 9, ["from"] = "big", ["data"] = new byte[size].Concat(block).ToArray() });

            // the second page starts with the block. One zero follows the data.
            var length = 4071;
            while (Large(length).Length - 1 - block.Length > 4071) length--;

            var builder = new V7Builder();
            var rows = builder.Add("rows", Document(1, "first"), Document(1, "second"), Document(9, "big"));
            rows[2].Document = Large(length);
            var other = builder.Add("other", Document(1, "o"), Document(2, "p"));
            builder.Build();
            var last = rows[2].Extend + 1;
            builder.Set(other[0].NodePage, other[0].LinkOffset + 16, (ushort)77);
            builder[last][4] = PageV7.TYPE_DATA;
            builder.Set(rows[1].NodePage, rows[1].LinkOffset, last);
            builder.Set(rows[1].NodePage, rows[1].LinkOffset + 4, (ushort)0);

            var (docs, errors) = Issue2823_Damage_Tests.Read(builder);

            docs["rows"].Should().BeEquivalentTo("1 first", "1 second", "9 big");
            docs["other"].Should().Equal("1 o", "2 p");
            errors.Should().Contain(x => x.Contains($"page {last} is an extend page of another document"));
        }

        /// <summary>
        /// The links of the entries of "rows" are wrong, but its documents are all there. Document 2 of "other" lost its data block.
        /// </summary>
        [Theory]
        [InlineData(0, -1)]
        [InlineData(0, 1)]
        [InlineData(2, -1)]
        [InlineData(2, 1)]
        public void Collection_does_not_take_the_document_of_another_one_if_its_own_is_there(int second, int third)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Document(1, "a", 5000), Document(2, "b", 5000), Document(3, "c", 5000));
            var other = builder.Add("other", Document(2, "o", 5000), Document(7, "p", 5000));
            builder.Build();
            builder.Relink(rows[1], rows[second]);
            if (third >= 0) builder.Relink(rows[2], rows[third]);
            builder.Set(other[0].Page, other[0].BlockOffset + 2, NO_PAGE);

            var (docs, errors) = Issue2823_Damage_Tests.Read(builder);

            docs["rows"].Should().NotContain("2 o");
            if (docs["rows"].Contains("2 b") == false) errors.Should().Contain(x => x.Contains("(_id 2)"));
            if (second == 0 && third == 1) docs["rows"].Should().BeEquivalentTo("1 a", "2 b", "3 c");
        }

        /// <summary>
        /// The entry of document 17 is wrong, and an entry of another collection is the only one that leads to it
        /// </summary>
        [Fact]
        public void Document_that_only_an_entry_of_another_collection_leads_to_is_read()
        {
            var builder = new V7Builder();
            var first = builder.Add("first", Document(1, "a"), Document(28, "b"));
            var rows = builder.Add("rows", Document(14, "c"), Document(17, "d"), Document(25, "e"));
            builder.Build();
            builder.Relink(first[0], rows[1]);
            builder.Relink(rows[1], rows[2]);

            var (docs, errors) = Issue2823_Damage_Tests.Read(builder);

            docs["first"].Should().BeEquivalentTo("1 a", "28 b");
            docs["rows"].Should().BeEquivalentTo("14 c", "17 d", "25 e");
            errors.Should().ContainSingle(x => x.Contains($"(_id 17) was read at {rows[1].Address}, where the entry of another document leads to"));
        }

        /// <summary>
        /// The entry of document 1 leads to document 2 of a collection that is lost, and document 2 of "rows" is lost as well
        /// </summary>
        [Fact]
        public void Document_of_a_lost_collection_does_not_replace_a_lost_one()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Document(1, "a", 3000), Document(2, "b", 3000), Document(3, "c", 3000));
            var lost = builder.Add("lost", Document(1, "x"), Document(2, "y"), Document(3, "z"));
            builder.Build();
            builder.Relink(rows[0], lost[1]);
            Array.Clear(builder[rows[1].Page], 0, 4096);
            Array.Clear(builder[builder.CollectionPage(1)], 0, 4096);

            var (docs, errors) = Issue2823_Damage_Tests.Read(builder);

            docs["rows"].Should().Contain("3 c").And.NotContain("2 y");
            errors.Should().Contain(x => x.Contains($"on page {lost[1].Page} were not copied") && x.Contains("(_id 2)"));
        }

        /// <summary>
        /// v3 rounds the _id of a date, and v4 cuts the same date in the index. So the first entry has a lower key than its document,
        /// whose _id is the key of the second entry.
        /// </summary>
        [Fact]
        public void Second_document_with_the_same_date_is_found_by_its_extend_page()
        {
            var date = new DateTime(2016, 3, 4, 5, 6, 7, DateTimeKind.Utc);
            V7Builder.Entry Row(long ticks, string from) => new V7Builder.Entry { Key = date, DateTicks = date.Ticks + ticks, Document = BsonSerializer.Serialize(Document(date, from, 5000)) };

            var builder = new V7Builder();
            var rows = builder.Add("rows", Row(-TimeSpan.TicksPerMillisecond, "a"), Row(0, "b"));
            builder.Build();
            builder.Set(rows[1].Page, rows[1].BlockOffset + 2, NO_PAGE);

            var (docs, errors) = Issue2823_Damage_Tests.Read(builder);

            docs["rows"].Select(x => x.Split(' ').Last()).Should().BeEquivalentTo("a", "b");
            errors.Should().ContainSingle(x => x.Contains($"was read from extend page {rows[1].Extend}"));
        }

        /// <summary>
        /// The number of documents is wrong and fits by chance, and one of them was found by its extend page
        /// </summary>
        [Fact]
        public void Document_without_an_entry_is_still_searched_after_another_one_was_found()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Document(1, "a"), Document(2, "b"), Document(3, "c", 5000));
            builder.Build();
            builder.Set(rows[1].NodePage, rows[1].LinkOffset, uint.MaxValue);
            builder.Set(rows[1].NodePage, rows[1].LinkOffset + 4, ushort.MaxValue);
            builder.Set(rows[2].Page, rows[2].BlockOffset + 2, NO_PAGE);
            builder.Set(builder.CollectionPage(0), 25 + 4 + "rows".Length, 2u);

            var (docs, _) = Issue2823_Damage_Tests.Read(builder);

            docs["rows"].Should().BeEquivalentTo("1 a", "2 b", "3 c");
        }

        /// <summary>
        /// Damage of another collection makes the second document with an _id come last. It is too large for this version.
        /// </summary>
        [Fact]
        public void Second_document_with_an_id_that_is_too_large_is_named()
        {
            var builder = new V7Builder();
            builder.Add("rows", Document(1, "a"), Document(1, "b", 16_700_000));
            var other = builder.Add("other", Document(1, "o"), Document(2, "p"));
            builder.Build();
            builder.Set(other[0].NodePage, other[0].LinkOffset + 16, (ushort)77);

            Action read = () => Issue2823_Damage_Tests.Read(builder);

            read.Should().Throw<LiteException>().WithMessage("The document of index entry * (_id 1) in collection `rows` has * bytes, and the limit*");
        }

        /// <summary>
        /// A document in the collection of the file chunks that is no chunk, and whose entry has a wrong link
        /// </summary>
        [Fact]
        public void Document_that_is_no_chunk_is_not_reported_as_read()
        {
            var builder = new V7Builder();
            var chunks = builder.Add("_chunks", Document("f\\00000", "a"), Document("f\\00001", "b"), Document("other", "c"));
            builder.Build();
            builder.Set(chunks[2].NodePage, chunks[2].LinkOffset, NO_PAGE);

            var (docs, errors) = Issue2823_Damage_Tests.Read(builder);

            docs["_chunks"].Should().HaveCount(2);
            errors.Should().Contain(x => x.Contains("(_id \"other\")")).And.NotContain(x => x.Contains("(_id \"other\") was read"));
        }

        [Fact]
        public void Entry_keeps_its_key_without_its_page()
        {
            var values = new List<BsonValue>
            {
                7, 1.5, "", "text", new string('x', 500), new DateTime(2016, 3, 4, 5, 6, 7, DateTimeKind.Utc), new BsonDocument { ["a"] = 1 }
            };
            var builder = new V7Builder();
            var rows = builder.Add("rows", values.Select(x => Document(x, "r")).ToArray());
            builder.Build();

            foreach (var row in rows)
            {
                var nodes = new PageV7(row.NodePage, builder[row.NodePage]).Nodes;

                foreach (var node in nodes)
                {
                    var key = node.ReadKey();

                    for (var i = 0; i < 2; i++)
                    {
                        node.Detach().Should().BeSameAs(node);
                        node.ReadKey().Should().Be(key);
                        if (key is object) node.ReadKey().Type.Should().Be(key.Type);
                    }
                }
            }
        }

        private static BsonDocument Document(BsonValue id, string from, int size = 20) => Issue2823_Damage_Tests.Document(id, from, size);
    }
}
