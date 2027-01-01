using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using FluentAssertions;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Damage that makes an intact document look like another one, or an old block look like a real one
    /// </summary>
    public class Issue2826_Displaced_Tests
    {
        private static BsonDocument[] Docs(int count, int size) =>
            Enumerable.Range(1, count).Select(i => new BsonDocument { ["_id"] = i, ["own"] = i, ["data"] = new byte[size] }).ToArray();

        private static void ShouldBeRight(IEnumerable<BsonDocument> docs) => docs.Should().OnlyContain(x => x["_id"] == x["own"]);

        /// <summary>
        /// Block 2 has the number of a lost one, and the number of block 3 leads the entry of document 2 to document 3
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Document_that_only_the_entry_of_another_one_leads_to_is_read(bool hasOther)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(4, 100));
            if (hasOther) builder.Add("more", Docs(2, 100));
            builder.Build();
            builder.Set(rows[1].Page, rows[1].BlockOffset, (ushort)7);
            builder.Set(rows[2].Page, rows[2].BlockOffset, (ushort)1);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 2, 3, 4);
            ShouldBeRight(result["rows"]);
            result.Messages().Should().Contain(x => x.Contains("(_id 3) was read at") && x.Contains("because it was not found at"));
        }

        /// <summary>
        /// An old copy of document 3 is in the block of document 2, and the present one is damaged
        /// </summary>
        [Fact]
        public void Old_copy_in_the_block_of_another_document_is_read()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(4, 100));
            builder.Build();
            var page = builder[rows[0].Page];
            Array.Copy(page, rows[2].BlockOffset + 2, page, rows[1].BlockOffset + 2, rows[2].Document.Length + 6);
            builder.Set(rows[0].Page, rows[2].BlockOffset, (ushort)9);
            Array.Clear(page, rows[2].BlockOffset + 8, 60);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 3, 4);
            result.Messages().Should().Contain(x => x.Contains("(_id 2)"));
        }

        /// <summary>
        /// The length of document 2 reaches behind document 3. If the page counts only two, nothing tells where the last one starts.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(2)]
        public void Repair_of_a_length_does_not_lose_the_document(int count)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(3, 500));
            builder.Build();
            builder.Set(rows[0].Page, rows[1].BlockOffset + 6, (ushort)(rows[1].Document.Length + 8 + rows[2].Document.Length + 1110));
            builder.Set(rows[0].Page, V7Image.ItemCount, (ushort)count);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(Enumerable.Range(1, count));
            ShouldBeRight(result["rows"]);
        }

        [Theory]
        [InlineData(10)]
        [InlineData(200)]
        public void Old_block_that_ends_behind_the_content_does_not_hide_the_last_document(int tail)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(6, 200));
            builder.Build();
            var page = rows[0].Page;
            var noise = new byte[300];
            new Random(5).NextBytes(noise);
            noise.CopyTo(builder[page], rows[3].BlockOffset);

            var position = rows[4].BlockOffset + 30;
            var length = rows[5].BlockOffset + 8 + rows[5].Document.Length + tail - position - 8;
            builder.Set(page, position, (ushort)4);
            builder.Set(page, position + 2, V7Image.None);
            builder.Set(page, position + 6, (ushort)length);
            builder.Set(page, position + 8, (uint)length);

            Issue2826_Fixture.UpgradeAny(builder.ToArray()).Ids("rows").Should().Equal(1, 2, 3, 6);
        }

        /// <summary>
        /// Document 3 and its entry both got the _id 2, and the entry leads nowhere. Another index still leads to it.
        /// </summary>
        [Fact]
        public void Second_document_with_an_id_does_not_end_the_upgrade()
        {
            var builder = new V7Builder { SecondIndex = "own" };
            var rows = builder.Add("rows", Docs(5, 10));
            builder.Build();
            var nodes = (int)rows[0].NodePage;
            var bytes = AddSecondIndex(builder, nodes);

            var start = (int)rows[2].Page * V7Image.PageSize + rows[2].BlockOffset + 8;
            bytes[IndexOf(bytes, start, "\u0010_id\0") + 5] = 2;
            var link = nodes * V7Image.PageSize + rows[2].LinkOffset;
            bytes[link - 4].Should().Be(3);
            bytes[link - 4] = 2;
            bytes[link + 4] = 99;

            var result = Issue2826_Fixture.UpgradeAny(bytes);

            result.Ids("rows").Should().Equal(1, 2, 4, 5);
            ShouldBeRight(result["rows"]);
            result.Messages().Should().Contain(x => x.StartsWith("Duplicate _id 2 in collection 'rows'"));
        }

        /// <summary>
        /// The link of entry 2 is damaged, and so is the key of entry 3, which is now 2 as well. Another index leads to both.
        /// </summary>
        [Fact]
        public void Entry_with_a_damaged_key_does_not_hide_a_lost_document()
        {
            var builder = new V7Builder { SecondIndex = "own" };
            var rows = builder.Add("rows", Docs(5, 10));
            builder.Build();
            var nodes = (int)rows[0].NodePage;
            var bytes = AddSecondIndex(builder, nodes);
            bytes[nodes * V7Image.PageSize + rows[1].LinkOffset + 4] = 99;
            bytes[nodes * V7Image.PageSize + rows[2].LinkOffset - 4] = 2;

            var result = Issue2826_Fixture.UpgradeAny(bytes);

            result.Ids("rows").Should().Equal(1, 2, 3, 4, 5);
            ShouldBeRight(result["rows"]);
        }

        /// <summary>
        /// A page was read from another place, and its own one is behind the end of the file
        /// </summary>
        [Fact]
        public void Documents_of_a_page_whose_place_is_cut_off_are_reported()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(5, 1500));
            builder.Add("more", Docs(1, 100));
            builder.Build();
            var bytes = builder.ToArray();
            var last = bytes.Length / V7Image.PageSize;
            var old = (int)rows[4].Page;

            // the data page is now the last one of the file, and then written over the collection page
            Array.Resize(ref bytes, bytes.Length + V7Image.PageSize);
            Array.Copy(bytes, old * V7Image.PageSize, bytes, last * V7Image.PageSize, V7Image.PageSize);
            Array.Clear(bytes, old * V7Image.PageSize + 4, V7Image.PageSize - 4);
            Write(bytes, old * V7Image.PageSize + V7Image.PrevPage, V7Image.None);
            Write(bytes, old * V7Image.PageSize + V7Image.NextPage, V7Image.None);
            Write(bytes, last * V7Image.PageSize, (uint)last);
            Write(bytes, 59, (uint)last);
            foreach (var row in rows.Where(x => x.Page == old)) Write(bytes, (int)row.NodePage * V7Image.PageSize + row.LinkOffset, (uint)last);
            Array.Copy(bytes, last * V7Image.PageSize, bytes, (int)builder.CollectionPage(0) * V7Image.PageSize, V7Image.PageSize);
            Array.Resize(ref bytes, bytes.Length - V7Image.PageSize);

            var result = Issue2826_Fixture.UpgradeAny(bytes);

            result.Messages().Should().Contain(x => x.Contains($"on page {last} were not copied") && x.Contains("(_id 5)"));
            result.Messages().Should().NotContain(x => x.StartsWith("The header names"));
        }

        /// <summary>
        /// v5 takes a path that ends with a dot for the whole document, which is too large for an index key
        /// </summary>
        [Theory]
        [InlineData("n=$.n", '.')]
        [InlineData("n=$.n", '~')]
        [InlineData("n=$.n", '\u00EE')]
        [InlineData("m=$.person.n", '.')]
        [InlineData("m=$.person.n", '/')]
        public void Damaged_name_of_a_field_does_not_end_the_upgrade(string index, char last)
        {
            var docs = Docs(3, 1500);
            foreach (var doc in docs) doc["person"] = new BsonDocument { ["n"] = 1, ["text"] = new string('x', 1200) };
            var builder = new V7Builder { SecondIndex = index };
            builder.Add("rows", docs);
            builder.Build();
            var page = builder[builder.CollectionPage(0)];
            page[IndexOf(page, 0, index) + index.Length - 1] = (byte)last;

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 2, 3);
            result.Messages().Should().Contain(x => x.Replace('\'', '`').StartsWith($"Index `{index[0]}` of collection `rows` was not created"));
        }

        /// <summary>
        /// The length of the index name is too small, and the mark for a unique index is damaged as well
        /// </summary>
        [Theory]
        [InlineData(7u)]
        [InlineData(8u)]
        public void Index_whose_entry_is_damaged_is_not_created(uint length)
        {
            var builder = new V7Builder { SecondIndex = "name=$.own" };
            builder.Add("rows", Docs(5, 1500));
            builder.Build();
            var page = builder.CollectionPage(0);
            var second = IndexOf(builder[page], 0, "name=$.own") - 4;
            Array.Copy(builder[page], IndexOf(builder[page], 0, "_id") + 4, builder[page], second + 4 + 10 + 1, 12);
            builder.Set(page, second, length);
            builder[page][second + 4 + 10] = 77;

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 2, 3, 4, 5);
            result.Messages().Should().Contain(x => x.StartsWith("Index `name` of collection `rows` was not created: its entry in the list of indexes is damaged"));
        }

        /// <summary>
        /// A damaged entry of `rows` leads to the page of `more`, whose collection page is lost. Document 2 of `more` has the _id of a
        /// lost document of `rows`.
        /// </summary>
        [Fact]
        public void Document_of_a_lost_collection_is_not_read_for_a_lost_one()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(4, 3000));
            var foreign = Docs(3, 100);
            foreach (var doc in foreign) doc["own"] = 100 + doc["_id"].AsInt32;
            var more = builder.Add("more", foreign);
            builder.Build();
            builder.Relink(rows[0], more[2]);
            Array.Clear(builder[rows[1].Page], 0, V7Image.PageSize);
            Array.Clear(builder[builder.CollectionPage(1)], 0, V7Image.PageSize);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Contain(new[] { 3, 4 });
            ShouldBeRight(result["rows"]);
            result.Messages().Should().Contain(x => x.Contains($"on page {more[1].Page} were not copied") && x.Contains("(_id 2)"));
        }

        /// <summary>
        /// Only the last step of the upgrade finds a document that no entry leads to. Then the pages behind the last one of the header count.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Gap_that_is_found_last_tells_about_the_pages_behind_the_end(bool hasGap)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(2, 100));
            builder.Build();
            var page = rows[0].Page;

            if (hasGap) WriteBlock(builder[page], rows[1].BlockOffset + 8 + rows[1].Document.Length, 2, 9);

            var bytes = builder.ToArray();
            var tail = bytes.Length / V7Image.PageSize;
            var added = new byte[V7Image.PageSize];
            Write(added, 0, (uint)tail);
            added[4] = 4;
            Write(added, V7Image.PrevPage, V7Image.None);
            Write(added, V7Image.NextPage, V7Image.None);
            WriteBlock(added, 25, 0, 50);

            var messages = Issue2826_Fixture.UpgradeAny(bytes.Concat(added).ToArray()).Messages();

            messages.Count(x => x.Contains($"on page {page} were not copied") && x.Contains("(_id 9)")).Should().Be(hasGap ? 1 : 0);
            messages.Count(x => x.Contains($"on page {tail} were not copied") && x.Contains("(_id 50)")).Should().Be(hasGap ? 1 : 0);
            if (hasGap == false) messages.Should().BeEmpty();
        }

        private static void WriteBlock(byte[] page, int position, ushort index, int id)
        {
            var document = BsonSerializer.Serialize(new BsonDocument { ["_id"] = id, ["own"] = id, ["data"] = new byte[100] });
            BitConverter.GetBytes(index).CopyTo(page, position);
            Write(page, position + 2, V7Image.None);
            BitConverter.GetBytes((ushort)document.Length).CopyTo(page, position + 6);
            document.CopyTo(page, position + 8);
            BitConverter.GetBytes((ushort)(index + 1)).CopyTo(page, V7Image.ItemCount);
        }

        /// <summary>
        /// Write a second index with the entries of the first one
        /// </summary>
        private static byte[] AddSecondIndex(V7Builder builder, int nodes)
        {
            var bytes = builder.ToArray();
            var added = bytes.Length / V7Image.PageSize;
            var start = added * V7Image.PageSize;
            Array.Resize(ref bytes, bytes.Length + V7Image.PageSize);
            Array.Copy(bytes, nodes * V7Image.PageSize, bytes, start, V7Image.PageSize);
            Write(bytes, start, (uint)added);
            Write(bytes, 59, (uint)added);

            var position = start + 25;

            for (var i = BitConverter.ToUInt16(bytes, start + V7Image.ItemCount); i > 0; i--)
            {
                bytes[position + 3] = 1;
                var link = position + 19 + BitConverter.ToUInt16(bytes, position + 16) + 6;
                var levels = bytes[position + 2];

                for (var j = 0; j < 2 * levels; j++)
                {
                    if (BitConverter.ToUInt32(bytes, link + 6 * j) == nodes) Write(bytes, link + 6 * j, (uint)added);
                }

                position = link + 12 * levels;
            }

            var page = (int)builder.CollectionPage(0) * V7Image.PageSize;
            var first = IndexOf(bytes, page, "_id") + 4;
            var second = IndexOf(bytes, page, "own") + 4;
            Array.Copy(bytes, first, bytes, second, 12);
            Write(bytes, second, (uint)added);
            Write(bytes, second + 6, (uint)added);

            return bytes;
        }

        private static void Write(byte[] bytes, int position, uint value) => BitConverter.GetBytes(value).CopyTo(bytes, position);

        private static int IndexOf(byte[] bytes, int start, string text)
        {
            var wanted = Encoding.ASCII.GetBytes(text);
            return Enumerable.Range(start, bytes.Length - start - wanted.Length).First(x => bytes.Skip(x).Take(wanted.Length).SequenceEqual(wanted));
        }
    }
}
