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
            var builder = new V7Builder { SecondIndex = "name=$.from" };
            var rows = builder.Add("rows", Document(1, "ann"), Document(2, "bob"), Document(3, "cid"));
            var temp = builder.Add("temp", Document("ann", "x"), Document("bob", "x"), Document("cid", "x"));
            builder.Build();

            // the _id index of "temp" becomes the second index of "rows"
            for (var i = 0; i < 3; i++) builder.Relink(temp[i], rows[i]);
            var first = 25 + 4 + 4 + 8 + 4 + 4 + "_id".Length + 1;
            var second = 25 + 4 + 4 + 8 + 4 + 24 + 4 + builder.SecondIndex.Length + 1;
            Buffer.BlockCopy(builder[builder.CollectionPage(1)], first, builder[builder.CollectionPage(0)], second, 12);
            Array.Clear(builder[builder.CollectionPage(1)], 0, 4096);
            builder[0][GetCountOffset(builder[0], "rows")] = 1;

            SetId(builder, rows[2], 1);
            builder.Set(rows[2].NodePage, rows[2].LinkOffset, uint.MaxValue);
            builder.Set(rows[2].NodePage, rows[2].LinkOffset + 4, ushort.MaxValue);

            var (docs, errors) = Read(builder);

            docs["rows"].Should().Equal("1 ann", "2 bob", "1 cid");
            errors.Should().Contain(x => x.StartsWith($"The document at {rows[2].Address} was read last: its _id is 1, ") && x.EndsWith("(key \"cid\") leads to it"));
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
            errors.Should().Contain(x => x.Contains("no readable index leads to them") && x.Contains(rows[3].Address))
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
            builder[builder.CollectionPage(0)][4] = 77;

            var messages = Issue2826_Fixture.UpgradeAny(builder.ToArray()).Messages();

            messages.Should().OnlyHaveUniqueItems().And.Contain(x => x.Contains("unknown type 77"));
        }

        private static BsonDocument Document(BsonValue id, string from, int size = 20) =>
            new BsonDocument { ["_id"] = id, ["from"] = from, ["data"] = new byte[size] };

        // the number of collections stands before the length of the first name
        private static int GetCountOffset(byte[] header, string first) =>
            Enumerable.Range(0, 4000).First(x => System.Text.Encoding.ASCII.GetString(header, x, first.Length) == first) - 5;

        // the document starts with its length and the name of the _id
        private static void SetId(V7Builder builder, V7Builder.Entry entry, uint id) => builder.Set(entry.Page, entry.BlockOffset + 8 + 4 + 5, id);

        private static (Dictionary<string, List<string>> Documents, List<string> Errors) Read(V7Builder builder)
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
