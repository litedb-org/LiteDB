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
    /// Damaged v4 files in which two documents end up with the same _id: the intact one comes first, the other one last,
    /// and the report names the right documents.
    /// </summary>
    [Collection(nameof(Issue2823_Tests))]
    public class Issue2823_Damage_Tests
    {
        [Fact]
        public void Document_with_a_damaged_id_does_not_hide_the_loss_of_another_one()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Enumerable.Range(1, 8).Select(x => Document(x, "doc" + x, x == 8 ? 3900 : 900)).ToArray());
            builder.Build();
            SetId(builder, rows[1], 8);
            Array.Clear(builder[rows[7].Page], 0, 4096);

            var (docs, errors) = Read(builder);

            docs["rows"].Should().Equal("1 doc1", "3 doc3", "4 doc4", "5 doc5", "6 doc6", "7 doc7", "8 doc2");
            errors.Should().Contain(x => x.StartsWith($"The document at {rows[1].Address} was read last: its _id is 8, ") && x.Contains("(_id 2) leads to it"))
                .And.Contain(x => x.Contains($"were not found on page {rows[7].Page}") && x.Contains("(_id 8)"))
                .And.Contain("v4 counted 8 documents in collection `rows`, and 7 were read")
                .And.HaveCount(3);
        }

        [Fact]
        public void Document_that_an_entry_misses_is_reported_once()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Document(1, "a"), Document(2, "b"), Document(2, "c"), Document(3, "d"));
            builder.Build().Set(rows[2].Page, rows[2].BlockOffset, (ushort)77);

            var (docs, errors) = Read(builder);

            docs["rows"].Should().Equal("1 a", "2 b", "3 d", "2 c");
            errors.Should().ContainSingle().Which.Should().Contain("(_id 2) was read at").And.Contain("there is no such data block");
        }

        [Fact]
        public void Document_that_only_a_wrong_entry_names_is_read_for_its_own_entry()
        {
            // one document per page, so that a single entry decides whose page it is
            var builder = new V7Builder();
            var rows = builder.Add("rows", Document(1, "a", 3900), Document(2, "b", 3900), Document(3, "c", 3900));
            builder.Build();
            builder.Relink(rows[0], rows[1]);
            builder.Relink(rows[1], rows[2]);

            var (docs, errors) = Read(builder);

            // nothing leads to the page of "a" any more, so its collection is unknown
            docs["rows"].Should().BeEquivalentTo("2 b", "3 c");
            errors.Should().ContainSingle(x => x.Contains("(_id 2) was read at " + rows[1].Address))
                .And.ContainSingle(x => x.Contains(rows[0].Address + " (_id 1)"));
        }

        [Fact]
        public void Document_that_another_index_names_comes_last_if_its_id_is_repeated()
        {
            var builder = BuildWithSecondIndex(out var rows);
            SetId(builder, rows[2], 1);
            builder.Set(rows[2].NodePage, rows[2].LinkOffset, uint.MaxValue);
            builder.Set(rows[2].NodePage, rows[2].LinkOffset + 4, ushort.MaxValue);

            var (docs, errors) = Read(builder);

            docs["rows"].Should().Equal("1 ann", "2 bob", "1 cid");
            errors.Should().Contain(x => x.StartsWith($"The document at {rows[2].Address} was read last: its _id is 1, ") && x.EndsWith("(key \"cid\") leads to it"));
        }

        [Theory]
        [InlineData("1>2 2>1")]
        [InlineData("1>2 2>3 3>1")]
        [InlineData("1>2 2>3 3>4")]
        [InlineData("4>3 3>2 2>1")]
        [InlineData("2>5 5>x")]
        public void Several_damaged_links_give_each_document_to_its_entry(string links)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Enumerable.Range(1, 6).Select(x => Document(x, "doc" + x)).ToArray());
            builder.Build();

            var damaged = links.Split(' ').Select(x => x.Split('>')).ToList();

            foreach (var link in damaged)
            {
                var entry = rows[int.Parse(link[0]) - 1];

                if (link[1] == "x") builder.Set(entry.NodePage, entry.LinkOffset + 4, (ushort)99);
                else builder.Relink(entry, rows[int.Parse(link[1]) - 1]);
            }

            var (docs, errors) = Read(builder);

            // no entry leads to the document of a lost one: it is found on the page of the others
            docs["rows"].Should().BeEquivalentTo(Enumerable.Range(1, 6).Select(x => $"{x} doc{x}"));
            errors.Should().HaveCount(damaged.Count);
            foreach (var link in damaged) errors.Should().ContainSingle(x => x.Contains($"(_id {link[0]}) was read at {rows[int.Parse(link[0]) - 1].Address} "));
        }

        [Fact]
        public void Copies_behind_damaged_links_keep_the_order_of_the_index()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Document("a", "0"), Document("b", "1"), Document("B", "2"), Document("c", "3"));
            builder.Build();
            builder.Set(rows[1].NodePage, rows[1].LinkOffset + 4, (ushort)99);
            builder.Relink(rows[2], rows[1]);
            builder.Relink(rows[0], rows[2]);

            var (docs, _) = Read(builder);

            docs["rows"].Where(x => x[0] != 'a').Should().Equal("c 3", "b 1", "B 2");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Damaged_id_does_not_count_as_the_document_that_is_unreadable(bool isPageDamaged)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Enumerable.Range(1, 6).Select(x => Document(x, "doc" + x)).ToArray());
            builder.Build();
            SetId(builder, rows[1], 3);

            // the lengths of the document and of the block, or the type of the first field: one wrong length alone would be repaired
            if (isPageDamaged) builder.Set(rows[2].Page, rows[2].BlockOffset + 6, (ushort)60000);
            if (isPageDamaged) builder.Set(rows[2].Page, rows[2].BlockOffset + 8, 2147483647u);
            else builder[rows[2].Page][rows[2].BlockOffset + 12] = 200;

            var (docs, errors) = Read(builder);

            docs["rows"].Should().Contain("3 doc2").And.NotContain(x => x.EndsWith("doc3"));
            errors.Should().NotContain(x => x.Contains("(_id 3) was read at")).And.Contain(x => x.Contains("(_id 2) leads to it"));
        }

        [Fact]
        public void Damaged_id_and_damaged_key_are_not_taken_for_wrong_links()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Enumerable.Range(1, 6).Select(x => Document(x, "doc" + x)).ToArray());
            builder.Build();

            // the _id of document 5 and the key of entry 2 become 6
            SetId(builder, rows[4], 6);
            builder.Set(rows[1].NodePage, rows[1].LinkOffset - 4, 6u);

            var (docs, errors) = Read(builder);

            docs["rows"].Should().Equal("1 doc1", "3 doc3", "4 doc4", "6 doc6", "2 doc2", "6 doc5");
            errors.Should().HaveCount(2)
                .And.ContainSingle(x => x.Contains("(_id 6) has _id 2: one of them is damaged"))
                .And.ContainSingle(x => x.StartsWith($"The document at {rows[4].Address} was read last") && x.EndsWith("(_id 5) leads to it"));
        }

        [Theory]
        [InlineData(new[] { 4, 5, 7, 8 }, "5>7 7>5", 4, 5, new[] { "5 doc5", "7 doc7", "8 doc8", "5 doc4" })]
        [InlineData(new[] { 5, 7, 8, 9 }, "5>7 7>5", 9, 5, new[] { "5 doc5", "7 doc7", "8 doc8", "5 doc9" })]
        public void Damaged_id_does_not_hide_exchanged_links(int[] ids, string links, int damaged, int id, string[] expected)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", ids.Select(x => Document(x, "doc" + x)).ToArray());
            builder.Build();

            foreach (var link in links.Split(' ').Select(x => x.Split('>').Select(int.Parse).ToArray()))
            {
                builder.Relink(rows[Array.IndexOf(ids, link[0])], rows[Array.IndexOf(ids, link[1])]);
            }

            SetId(builder, rows[Array.IndexOf(ids, damaged)], (uint)id);

            var (docs, _) = Read(builder);

            docs["rows"].OrderBy(x => x[0] == '5' && x != "5 doc5").ThenBy(x => x).Should().Equal(expected);
            docs["rows"].First(x => x[0] == '5').Should().Be("5 doc5");
        }

        [Fact]
        public void Copies_that_only_entries_of_other_documents_lead_to_all_arrive_in_the_order_of_the_index()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Document(1, "a"), Document(2, "b"), Document(3, "c"), Document(3, "d"), Document(3, "e"), Document(4, "f"));
            builder.Build();
            builder.Relink(rows[0], rows[2]);
            builder.Relink(rows[1], rows[3]);
            foreach (var row in new[] { rows[2], rows[3] }) builder.Set(row.NodePage, row.LinkOffset + 4, (ushort)99);

            var (docs, errors) = Read(builder);

            docs["rows"].Should().BeEquivalentTo("1 a", "2 b", "3 c", "3 d", "3 e", "4 f");
            docs["rows"].Where(x => x == "3 c" || x == "3 d").Should().Equal("3 c", "3 d");
            errors.Should().HaveCount(4).And.OnlyContain(x => x.Contains(" was read at "));
        }

        [Fact]
        public void Entry_that_leads_to_a_page_of_another_type_gets_its_document()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Document(1, "a"), Document(2, "b"), Document(3, "c"));
            builder.Build().Relink(rows[0], rows[1]);
            builder.Set(rows[1].NodePage, rows[1].LinkOffset, rows[1].NodePage);

            var (docs, errors) = Read(builder);

            docs["rows"].Should().BeEquivalentTo("1 a", "2 b", "3 c");
            errors.Should().HaveCount(2).And.OnlyContain(x => x.Contains(" was read at "));
        }

        [Fact]
        public void Truncated_file_reports_the_documents_behind_its_end()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Document(1, "a", 3900), Document(2, "b", 3900), Document(3, "c", 3900));
            builder.Build();

            // the header names five more pages, and the document of entry 2 was on one of them
            var last = (uint)builder.ToArray().Length / 4096 - 1;
            builder.Set(0, 25 + 27 + 1 + 2 + 4, last + 5);
            builder.Set(rows[1].NodePage, rows[1].LinkOffset, last + 3);
            Array.Clear(builder[rows[1].Page], 0, 4096);

            var (docs, errors) = Read(builder);

            docs["rows"].Should().Equal("1 a", "3 c");
            errors.Should().Contain(x => x.StartsWith("The file is truncated")).And.Contain(x => x.Contains("past the end of the file") && x.Contains("(_id 2)"));
        }

        [Fact]
        public void File_chunk_with_a_damaged_id_is_only_reported_as_lost()
        {
            var builder = new V7Builder();
            var chunks = builder.Add("_chunks", Document(@"f\00000", "a"), Document(@"f\00001", "b"));
            builder.Build();
            builder[chunks[1].Page][chunks[1].BlockOffset + 8 + 4 + 5 + 4 + 1] = (byte)'x';

            var (docs, errors) = Read(builder);

            docs["_chunks"].Should().ContainSingle();
            errors.Should().HaveCount(2).And.NotContain(x => x.Contains("was read with")).And.Contain(x => x.Contains("is not the id of a file chunk"));
        }

        [Fact]
        public void Two_copies_that_their_entries_miss_are_both_reported_as_read()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Document(1, "a"), Document(2, "b"), Document(2, "c"), Document(3, "d"), Document(4, "e"));
            builder.Build();
            builder.Relink(rows[1], rows[0]);
            builder.Relink(rows[2], rows[3]);
            builder.Relink(rows[0], rows[1]);
            builder.Relink(rows[3], rows[2]);

            var (docs, errors) = Read(builder);

            docs["rows"].Should().BeEquivalentTo("1 a", "2 b", "2 c", "3 d", "4 e");
            errors.Should().HaveCount(4).And.OnlyContain(x => x.Contains(" was read at "));
        }

        [Fact]
        public void Number_that_is_too_large_for_a_comparison_does_not_end_the_upgrade()
        {
            var builder = new V7Builder();
            builder.Add("rows", Document(1, "a"), Document(2, "b"));
            builder.Add("more", new V7Builder.Entry { Key = 1e300, Document = BsonSerializer.Serialize(Document(7, "c")) },
                new V7Builder.Entry { Key = double.NaN, Document = BsonSerializer.Serialize(Document(8, "d")) });
            builder.Build();

            var (docs, errors) = Read(builder);

            docs["more"].Should().Equal("7 c", "8 d");
            errors.Should().HaveCount(2).And.OnlyContain(x => x.Contains("one of them is damaged"));
        }

        [Fact]
        public void Document_of_another_collection_does_not_replace_the_one_with_its_id()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Document(1, "rows1", 3900), Document(2, "rows2", 3900), Document(3, "rows3", 3900));
            var temp = builder.Add("temp", Document(1, "temp1", 3900), Document(2, "temp2", 3900));
            builder.Build();
            builder.Relink(rows[2], temp[0]);
            builder.Set(rows[2].NodePage, rows[2].LinkOffset - 4, 1u);

            var (docs, errors) = Read(builder);

            docs["rows"].Should().Equal("1 rows1", "2 rows2", "1 temp1");
            docs["temp"].Should().Equal("1 temp1", "2 temp2");
            errors.Should().Contain(x => x.StartsWith($"The document at {temp[0].Address} was read last: ") && x.EndsWith("so it can belong to another one"))
                .And.Contain(x => x.Contains(rows[2].Address + " (_id 3)"));
        }

        [Fact]
        public void Too_large_document_with_a_repeated_id_ends_the_upgrade_with_its_reason()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Document(1, "large", 17000000), Document(1, "second", 4015));
            var temp = builder.Add("temp", Document(5, "x"), Document(6, "y"), Document(7, "z"));
            builder.Build().Relink(temp[1], rows[0]);

            Action read = () => Read(builder);

            read.Should().Throw<LiteException>().WithMessage("*(_id 1)*Make it smaller or delete it*");
        }

        [Theory]
        [InlineData(1)]
        [InlineData(4)]
        public void Too_large_document_without_an_entry_is_reported(int id)
        {
            // empty names of array elements: the current version writes numbers, which makes it too large
            const int count = 14000000 / 6;
            var stream = new MemoryStream();
            var writer = new BinaryWriter(stream);
            writer.Write(4 + 9 + 3 + 4 + count * 6 + 2);
            writer.Write(new byte[] { 0x10, (byte)'_', (byte)'i', (byte)'d', 0 });
            writer.Write(id);
            writer.Write(new byte[] { 4, (byte)'a', 0 });
            writer.Write(4 + count * 6 + 1);
            for (var i = 0; i < count; i++) { writer.Write((ushort)0x10); writer.Write(i); }
            writer.Write((ushort)0);

            var builder = new V7Builder();
            var rows = builder.Add("rows", new[] { 1, 2, 3 }.Select(x => new V7Builder.Entry { Key = x, Document = BsonSerializer.Serialize(Document(x, "doc" + x)) })
                .Concat(new[] { new V7Builder.Entry { Key = id, Document = stream.ToArray() } }).ToArray());
            builder.Build().Set(rows[3].NodePage, rows[3].LinkOffset, uint.MaxValue);
            builder.Set(rows[3].NodePage, rows[3].LinkOffset + 4, ushort.MaxValue);

            var (docs, errors) = Read(builder);

            docs["rows"].Should().Equal("1 doc1", "2 doc2", "3 doc3");
            errors.Should().Contain(x => x.Contains("no index of a known collection leads to them") && x.Contains(rows[3].Address))
                .And.Contain("v4 counted 4 documents in collection `rows`, and 3 were read");
        }

        [Fact]
        public void Id_that_changed_only_its_number_type_is_no_damage()
        {
            // an update in v4 changes the document only
            var builder = new V7Builder();
            builder.Add("rows", new V7Builder.Entry { Key = 0.1, Document = BsonSerializer.Serialize(Document(0.1m, "a")) },
                new V7Builder.Entry { Key = 2.5, Document = BsonSerializer.Serialize(Document(2.5m, "b")) },
                new V7Builder.Entry { Key = 1e300, Document = BsonSerializer.Serialize(Document(1e300, "c")) });
            builder.Build();

            var (docs, errors) = Read(builder);

            docs["rows"].Select(x => x.Split(' ')[1]).Should().Equal("a", "b", "c");
            errors.Should().BeEmpty();
        }

        [Fact]
        public void File_without_a_readable_collection_is_reported_once()
        {
            var builder = new V7Builder();
            builder.Add("rows", Document(1, "a"));
            builder.Build();
            builder[0][GetCountOffset(builder[0], "rows")] = 0;
            Array.Clear(builder[builder.CollectionPage(0)], 25, 4096 - 25);
            builder[builder.CollectionPage(0)][4] = 77;

            var messages = Issue2826_Fixture.UpgradeAny(builder.ToArray()).Messages();

            messages.Should().OnlyHaveUniqueItems().And.Contain(x => x.Contains("its type is 77"));
        }

        internal static V7Builder BuildWithSecondIndex(out List<V7Builder.Entry> rows, int second = 2, int third = 3, int size = 20, BsonDocument other = null)
        {
            var builder = new V7Builder { SecondIndex = "name=$.from" };
            rows = builder.Add("rows", Document(1, "ann", size), Document(second, "bob", size), Document(third, "cid", size));
            if (other != null) rows = rows.Concat(builder.Add("other", other)).ToList();
            var last = other == null ? 1 : 2;
            var temp = builder.Add("temp", Document("ann", "x"), Document("bob", "x"), Document("cid", "x"));
            builder.Build();

            // the _id index of "temp" becomes the second index of "rows"
            for (var i = 0; i < 3; i++) builder.Relink(temp[i], rows[i]);
            var source = 25 + 4 + 4 + 8 + 4 + 4 + "_id".Length + 1;
            var target = 25 + 4 + 4 + 8 + 4 + 24 + 4 + builder.SecondIndex.Length + 1;
            Buffer.BlockCopy(builder[builder.CollectionPage(last)], source, builder[builder.CollectionPage(0)], target, 12);
            Array.Clear(builder[builder.CollectionPage(last)], 0, 4096);
            builder[0][GetCountOffset(builder[0], "rows")] = (byte)last;

            return builder;
        }

        internal static BsonDocument Document(BsonValue id, string from, int size = 20) =>
            new BsonDocument { ["_id"] = id, ["from"] = from, ["data"] = new byte[size] };

        // the number of collections stands before the length of the first name
        private static int GetCountOffset(byte[] header, string first) =>
            Enumerable.Range(0, 4000).First(x => System.Text.Encoding.ASCII.GetString(header, x, first.Length) == first) - 5;

        // the document starts with its length and the name of the _id
        internal static void SetId(V7Builder builder, V7Builder.Entry entry, uint id) => builder.Set(entry.Page, entry.BlockOffset + 8 + 4 + 5, id);

        internal static (Dictionary<string, List<string>> Documents, List<string> Errors) Read(V7Builder builder)
        {
            var errors = new List<FileReaderError>();

            using (var stream = new MemoryStream(builder.ToArray()))
            using (var reader = new FileReaderV7(new EngineSettings { DataStream = stream }, errors))
            {
                reader.Open();

                var docs = new Dictionary<string, List<string>>();

                foreach (var name in reader.GetCollections())
                {
                    docs[name] = reader.GetDocuments(name).Select(x => $"{x["_id"].RawValue} {x["from"].AsString}").ToList();
                }

                return (docs, errors.Select(x => x.Message).ToList());
            }
        }
    }
}
