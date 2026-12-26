using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Damage of a small part of a page. In an encrypted file, one changed bit makes 16 bytes unreadable.
    /// </summary>
    public class Issue2826_Sectors_Tests
    {
        private const string Rows = "integers";
        private const uint Nowhere = 1_000_000u;

        private static BsonDocument[] Docs(int count, int size) => Enumerable.Range(1, count).Select(i => new BsonDocument { ["_id"] = i, ["data"] = new byte[size] }).ToArray();

        /// <summary>What a changed bit in an encrypted file leaves of a block of 16 bytes</summary>
        private static void Garble(byte[] page, int block) => new Random(block).NextBytes(page.AsSpan(block * 16, 16));

        [Fact]
        public void Exchanged_index_pages_with_unordered_ids_are_read_from_the_right_place()
        {
            var builder = new V7Builder { IsOrdered = false };
            var rows = builder.Add("rows", Docs(300, 10));
            builder.Build();
            var pages = rows.Select(x => x.NodePage).Distinct().ToList();
            pages.Should().HaveCountGreaterThan(3);

            foreach (var one in pages)
            {
                foreach (var two in pages.Where(x => x > one))
                {
                    var bytes = builder.ToArray();
                    builder[one].CopyTo(bytes, (int)two * V7Image.PageSize);
                    builder[two].CopyTo(bytes, (int)one * V7Image.PageSize);

                    var result = Issue2826_Fixture.UpgradeAny(bytes);

                    result.Ids("rows").Should().BeEquivalentTo(Enumerable.Range(1, 300));
                    result.Messages().Should().ContainSingle().Which.Should().Contain("were exchanged, as both page headers tell");
                }
            }
        }

        [Fact]
        public void Data_page_without_its_header_loses_nothing()
        {
            var image = new V7Image(true);
            var page = image.Documents(Rows)[7].Page;
            Garble(image[page], 0);

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().BeEmpty();
            result.Errors.Should().ContainSingle(x => x.StartsWith($"The start of data page {page} is lost. "));
        }

        [Fact]
        public void Garbled_block_of_a_collection_page_loses_nothing()
        {
            for (var block = 1; block < 14; block++)
            {
                var image = new V7Image(true);
                Garble(image[image.CollectionPage(Rows)], block);

                var result = Issue2826_Fixture.Upgrade(image);

                result.Lost.Should().BeEmpty("block {0} is not needed", block);
                result.Errors.Should().NotBeEmpty();
            }
        }

        /// <summary>
        /// No _id index of the file has a readable entry, so the other indexes are all that is left
        /// </summary>
        [Fact]
        public void Other_index_is_used_if_no_id_index_is_readable()
        {
            var image = new V7Image(false);

            foreach (var name in Corpus.Collections)
            {
                foreach (var page in image.Chain(image.Indexes(name)[0]).GroupBy(x => x.Page))
                {
                    var first = page.Where(x => x.BlockPage != V7Image.None).Min(x => x.Offset);

                    Array.Clear(image[page.Key], first, V7Image.PageSize - first);
                }
            }

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().NotContain(x => x.StartsWith(Rows + "/"));
            result.Errors.Should().Contain(x => x.Contains($"document(s) of collection `{Rows}` were read through another index, but the _id index does not have them"));
        }

        /// <summary>
        /// v4 can use a freed page again before it stops. Then both links of the page belong to another document.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        public void Extend_page_without_any_right_link_is_not_taken(int number)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(3, 15000));
            builder.Build();
            var page = rows[1].Extend + (uint)number;
            builder.Set(page, V7Image.PrevPage, Nowhere);
            builder.Set(page, V7Image.NextPage, Nowhere + 1);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 3);
            result.Messages().Should().Contain(x => x.Contains("(_id 2)") && x.Contains($"extend page {page} has no right link to the pages before and behind it"));
        }

        /// <summary>
        /// The page has more documents than the entries that lead to it. They belong to the collection of the other page.
        /// </summary>
        [Fact]
        public void Copied_data_page_adds_no_documents_to_a_collection()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(3, 10));
            var others = builder.Add("others", Enumerable.Range(101, 20).Select(i => new BsonDocument { ["_id"] = i, ["data"] = new byte[10] }).ToArray());
            builder.Build();
            builder[others[0].Page].CopyTo(builder[rows[0].Page], 0);
            // the pages are not equal, so the first one can be an old copy of the other one
            builder[others[0].Page][others[0].BlockOffset + 35] ^= 1;

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().BeEmpty();
            result.Ids("others").Should().HaveCount(20);
            result.Messages().Should().Contain(x => x.StartsWith($"Page {rows[0].Page} names itself {others[0].Page}"));
        }

        /// <summary>
        /// Pages next to a lost index page belong to its index, but a damaged link can lead there from any other index
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Damaged_link_to_a_lost_index_page_does_not_move_documents(bool isLostTwice)
        {
            var builder = new V7Builder();
            var collections = new[] { "one", "two" }.Select(x => builder.Add(x, Enumerable.Range(1, 300).Select(i => new BsonDocument { ["_id"] = i, ["from"] = x }).ToArray())).ToList();
            builder.Build();
            var pages = collections.Select(x => x.GroupBy(y => y.NodePage).ToList()).ToList();
            Array.Clear(builder[pages[0][1].Key], 0, V7Image.PageSize);
            // the last entry of a page of the other index
            builder.Set(pages[1][1].Key, pages[1][1].Last().LinkOffset + 12, pages[0][1].Key);
            if (isLostTwice) builder.Set(pages[1][2].Key, pages[1][2].First().LinkOffset + 6, pages[0][1].Key);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            foreach (var name in new[] { "one", "two" }) result[name].Select(x => x["from"].AsString).Should().OnlyContain(x => x == name);
            result.Ids("two").Should().BeEquivalentTo(Enumerable.Range(1, 300));
        }

        [Fact]
        public void All_documents_of_a_lost_page_are_named_if_the_collection_is_lost_as_well()
        {
            var builder = new V7Builder { IsOrdered = false };
            var rows = builder.Add("rows", Docs(300, 10));
            builder.Add("others", Docs(3, 10));
            builder.Build();
            var lost = rows.GroupBy(x => x.Page).First();
            lost.Select(x => x.NodePage).Distinct().Should().HaveCountGreaterThan(1);
            Array.Clear(builder[lost.Key], 0, V7Image.PageSize);
            Array.Clear(builder[builder.CollectionPage(0)], 0, V7Image.PageSize);

            var messages = Issue2826_Fixture.UpgradeAny(builder.ToArray()).Messages();

            foreach (var row in lost) messages.Should().ContainSingle(x => x.Contains($"were not found on page {lost.Key}") && x.Contains($"(_id {row.Key.AsInt32})"));
        }

        [Fact]
        public void Key_with_a_wrong_length_inside_is_not_read()
        {
            var builder = new V7Builder();
            var entries = Enumerable.Range(1, 3).Select(i => new V7Builder.Entry { Key = i, Document = BsonSerializer.Serialize(new BsonDocument { ["_id"] = i }) }).ToArray();
            var rows = builder.Add("rows", entries);
            builder.Build();
            // the four bytes of the key as the length of a document that goes on behind the entry
            builder[rows[0].NodePage][rows[0].LinkOffset - 5] = (byte)BsonType.Document;
            builder.Set(rows[0].NodePage, rows[0].LinkOffset - 4, 60u);

            var page = new LiteDB.Engine.PageV7(rows[0].NodePage, builder[rows[0].NodePage]);

            page.Nodes.Single(x => x.DataBlock.Index == rows[0].Index && x.HasDocument).ReadKey().Should().BeNull();
        }

        /// <summary>
        /// The upgrade fails where the stack is almost used up. That may not end the process, and the new file is removed.
        /// </summary>
        [Fact]
        public void Index_on_a_deeply_nested_value_does_not_end_the_process()
        {
            var builder = new V7Builder { SecondIndex = "deep=$.Value" };
            builder.Add("rows", new V7Builder.Entry { Key = 1, Document = NestedDocumentBytes(5000) });

            using var file = new TempFile();
            File.WriteAllBytes(file.Filename, builder.Build().ToArray());
            var before = File.ReadAllBytes(file.Filename);

            NestedDocuments.RunWithStack(1024, () =>
            {
                Action open = () => new LiteDatabase($"filename={file.Filename};upgrade=true").Dispose();

                open.Should().Throw<LiteException>();
            });

            File.ReadAllBytes(file.Filename).Should().Equal(before);
            Directory.GetFiles(Path.GetDirectoryName(file.Filename), Path.GetFileNameWithoutExtension(file.Filename) + "*").Should().ContainSingle();
        }

        /// <summary>{ _id: 1, Value: { v: { v: ... } } }</summary>
        private static byte[] NestedDocumentBytes(int depth)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);

            writer.Write(4 + 9 + 7 + depth * 8 - 3 + 1);
            writer.Write(new byte[] { 0x10, (byte)'_', (byte)'i', (byte)'d', 0, 1, 0, 0, 0 });
            writer.Write(new byte[] { 0x03, (byte)'V', (byte)'a', (byte)'l', (byte)'u', (byte)'e', 0 });

            for (var i = depth; i > 0; i--)
            {
                writer.Write(i * 8 - 3);
                if (i > 1) writer.Write(new byte[] { 0x03, (byte)'v', 0 });
            }

            writer.Write(new byte[depth + 1]);

            return stream.ToArray();
        }
    }
}
