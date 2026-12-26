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
    /// Each rule that the reader follows for index entries and documents without one, with a file that needs it
    /// </summary>
    public class Issue2826_Entries_Tests
    {
        private const uint Nowhere = 1_000_000u;
        private static int IndexOffset(string collection) => 25 + 4 + collection.Length + 8 + 4 + 4 + 3 + 1;
        private static BsonDocument[] Docs(string from, int first, int count, int size = 0) => Enumerable.Range(first, count)
            .Select(i => new BsonDocument { ["_id"] = i, ["from"] = from, ["data"] = new byte[size] }).ToArray();

        [Fact]
        public void Wrong_count_does_not_hide_a_loss()
        {
            const string Rows = "integers";
            var image = new V7Image(false);
            var chain = image.Chain(image.Indexes(Rows)[0]);
            image.Set(chain[7].Page, chain[7].DataBlockOffset, Nowhere);
            image.Set(chain[7].Page, chain[7].DataBlockOffset - 4, 8u);
            image.Set(chain[8].Page, chain[8].DataBlockOffset, Nowhere);
            image.Set(image.CollectionPage(Rows), 25 + 4 + Rows.Length, (uint)Corpus.Count - 2);
            Issue2826_Fixture.Read(image).Lost.Should().BeEmpty();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Doubt_is_reported_if_another_collection_has_gaps(bool head)
        {
            var b = new V7Builder();
            var first = b.Add("a1", Docs("a1", 1, 1));
            var second = b.Add("a2", Docs("a2", 1, 1));
            b.Build().Relink(first[0], second[0]);
            b.Set(second[0].NodePage, second[0].LinkOffset, Nowhere);
            Array.Clear(b[first[0].Page], 0, V7Image.PageSize);
            if (head) b.Set(3, IndexOffset("a2"), Nowhere);
            var r = Issue2826_Fixture.UpgradeAny(b.ToArray());
            r.Messages().Should().Contain(x => x.Contains("nothing but their own index entry confirms it"));
        }

        [Fact]
        public void Entry_that_leads_to_a_copied_document_is_reported()
        {
            var b = new V7Builder();
            var rows = b.Add("rows", Docs("rows", 1, 5, 2500));
            b.Build().Relink(rows[4], rows[0]);
            Array.Clear(b[rows[4].Page], 0, V7Image.PageSize);
            Issue2826_Fixture.UpgradeAny(b.ToArray()).Messages().Should().Contain(x => x.Contains("(_id 5)"));
        }

        [Fact]
        public void Own_document_is_better_than_the_linked_one()
        {
            var b = new V7Builder();
            var rows = b.Add("rows", Docs("rows", 1, 5));
            b.Build().Relink(rows[1], rows[2]);
            b.Set(rows[2].NodePage, rows[2].LinkOffset, Nowhere);
            var r = Issue2826_Fixture.UpgradeAny(b.ToArray());
            r.Ids("rows").Should().Contain(2);
        }

        [Fact]
        public void Two_damaged_ids_with_the_same_value_do_not_end_the_upgrade()
        {
            var b = new V7Builder();
            var rows = b.Add("rows", Docs("rows", 1, 5));
            b.Build();
            foreach (var x in new[] { 1, 3 }) b.Set(rows[x].Page, rows[x].BlockOffset + 8 + 4 + 5, 99u);
            Issue2826_Fixture.UpgradeAny(b.ToArray()).Ids("rows").Should().BeEquivalentTo(new[] { 1, 3, 5, 99 });
        }

        [Fact]
        public void Damaged_key_of_the_only_document_of_a_page_loses_nothing()
        {
            var b = new V7Builder();
            var rows = b.Add("rows", Docs("rows", 1, 1));
            b.Build().Set(rows[0].NodePage, rows[0].LinkOffset - 4, 5u);
            Issue2826_Fixture.UpgradeAny(b.ToArray()).Ids("rows").Should().Equal(1);
        }

        [Fact]
        public void Document_of_a_lost_collection_with_another_id_does_not_move()
        {
            var b = new V7Builder();
            var first = b.Add("a1", Docs("a1", 1, 1));
            var second = b.Add("a2", Docs("a2", 77, 1));
            b.Build().Relink(first[0], second[0]);
            Array.Clear(b[3], 0, V7Image.PageSize);
            var r = Issue2826_Fixture.UpgradeAny(b.ToArray());
            r["a1"].All(x => x["from"] == "a1").Should().BeTrue();
        }

        [Fact]
        public void Own_document_is_better_than_one_with_the_same_id_on_a_shared_page()
        {
            var b = new V7Builder();
            var first = b.Add("a1", Docs("a1", 1, 2));
            var second = b.Add("a2", Docs("a2", 1, 1));
            b.Build().Relink(first[0], second[0]);
            var r = Issue2826_Fixture.UpgradeAny(b.ToArray());
            r.Ids("a1").Should().Equal(1, 2);
            r["a1"].All(x => x["from"] == "a1").Should().BeTrue();
        }

        [Fact]
        public void Two_entries_with_one_key_do_not_end_the_upgrade()
        {
            var b = new V7Builder();
            var first = b.Add("a1", Docs("a1", 1, 2));
            var second = b.Add("a2", Docs("a2", 1, 1));
            b.Build().Relink(first[1], second[0]);
            b.Set(first[1].NodePage, first[1].LinkOffset - 4, 1u);
            Issue2826_Fixture.UpgradeAny(b.ToArray()).Ids("a1").Should().OnlyHaveUniqueItems();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Damaged_id_found_through_another_index_is_not_a_second_one(bool both)
        {
            const string Rows = "integers";
            var image = new V7Image(false);
            var chain = image.Chain(image.Indexes(Rows)[0]);
            var docs = image.Documents(Rows);
            foreach (var i in both ? new[] { 7, 10 } : new[] { 7 })
            {
                image.Set(chain[i].Page, chain[i].DataBlockOffset, Nowhere);
                image.Set(docs[i].Page, docs[i].DataOffset + 9, both ? 999u : 8u);
            }
            var r = Issue2826_Fixture.UpgradeAny(image.ToArray());
            r.Ids(Rows).Should().OnlyHaveUniqueItems().And.HaveCount(255);
            if (!both) r.Messages().Should().Contain(x => x.Contains($" {docs[7].Address}") && x.Contains("which another document or index entry has as well"));
        }

        [Fact]
        public void Entry_of_another_index_does_not_copy_a_foreign_document()
        {
            const string Rows = "integers";
            var image = new V7Image(false);
            var chain = image.Chain(image.Indexes(Rows)[0]);
            var docs = image.Documents(Rows);
            var other = image.Documents("strings")[5];
            // two entries with one key and no document: only the other indexes can help
            image.Set(chain[7].Page, chain[7].DataBlockOffset, Nowhere);
            image.Set(chain[7].Page, chain[7].DataBlockOffset - 4, 8u);
            image.Set(chain[8].Page, chain[8].DataBlockOffset, Nowhere);
            var entry = image.Chain(image.Indexes(Rows)[1]).Single(x => x.BlockPage == docs[20].Page && x.BlockIndex == docs[20].Index);
            image.Set(entry.Page, entry.DataBlockOffset, other.Page);
            image.Set(entry.Page, entry.DataBlockOffset + 4, other.Index);
            Issue2826_Fixture.Read(image).Lost.Should().BeEmpty();
        }

        [Fact]
        public void Two_documents_with_the_id_of_one_lost_entry()
        {
            const string Rows = "integers";
            var image = new V7Image(false);
            var chain = image.Chain(image.Indexes(Rows)[0]);
            var docs = image.Documents(Rows);
            foreach (var i in new[] { 7, 10 }) image.Set(chain[i].Page, chain[i].DataBlockOffset, Nowhere);
            image.Set(docs[10].Page, docs[10].DataOffset + 9, 7u);
            Issue2826_Fixture.UpgradeAny(image.ToArray()).Ids(Rows).Should().OnlyHaveUniqueItems().And.HaveCount(255);
        }

        [Fact]
        public void Document_found_through_another_index_is_not_reported_as_lost()
        {
            const string Rows = "integers";
            var image = new V7Image(false);
            var chain = image.Chain(image.Indexes(Rows)[0]);
            image.Set(chain[7].Page, chain[7].DataBlockOffset, Nowhere);
            image.Set(chain[7].Page, chain[7].DataBlockOffset - 4, 8u);
            image.Set(chain[8].Page, chain[8].DataBlockOffset, Nowhere);
            var errors = Issue2826_Fixture.Read(image).Errors;
            errors.Count(x => x.Contains("were not found on page")).Should().Be(1);
            errors.Single(x => x.Contains("were not found on page")).Should().StartWith("1 document(s)");
        }

        [Fact]
        public void One_chain_is_not_copied_into_many_collections()
        {
            var b = new V7Builder();
            var c = Enumerable.Range(0, 5).Select(i => b.Add("c" + i, Docs("c" + i, 1, 1, 9000))[0]).ToList();
            b.Build();
            foreach (var x in c.Skip(1)) b.Set(x.Page, x.BlockOffset + 2, c[0].Extend);
            var r = Issue2826_Fixture.UpgradeAny(b.ToArray());
            Enumerable.Range(0, 5).Count(i => r.ContainsKey("c" + i) && r["c" + i].Count > 0).Should().Be(2);
            foreach (var x in c.Skip(2)) r.Messages().Should().Contain(m => m.Contains(x.Address) && m.Contains("belongs to several other documents"));
        }

        [Fact]
        public void Chunk_with_a_damaged_id_is_reported()
        {
            var b = new V7Builder();
            var rows = b.Add("_chunks", new BsonDocument { ["_id"] = "f\\00000", ["data"] = new byte[10] }, new BsonDocument { ["_id"] = "f\\00001", ["data"] = new byte[10] });
            b.Build();
            b[rows[1].Page][rows[1].BlockOffset + 8 + 4 + 5 + 4 + 1] = (byte)'x';
            var r = Issue2826_Fixture.UpgradeAny(b.ToArray());
            r["_chunks"].Should().HaveCount(1);
            r.Messages().Should().Contain(x => x.Contains("which is not the id of a file chunk"));
        }

        [Fact]
        public void Lost_page_is_reported_by_the_entries_of_another_index()
        {
            const string Rows = "integers";
            var image = new V7Image(false);
            var docs = image.Documents(Rows);
            var chain = image.Chain(image.Indexes(Rows)[0]);
            var node = chain[100];
            var page = node.BlockPage;
            var lost = docs.Where(x => x.Value.Page == page).Select(x => x.Key).ToList();
            foreach (var p in chain.Where(x => x.BlockPage == page).Select(x => x.Page).Distinct()) Array.Clear(image[p], 0, V7Image.PageSize);
            Array.Clear(image[page], 0, V7Image.PageSize);
            var r = Issue2826_Fixture.Read(image);
            foreach (var i in lost) r.Errors.Should().Contain(x => x.Contains("code-" + i.ToString("D6")) || x.Contains($"(key {i})"));
        }

        [Fact]
        public void Each_entry_that_leads_to_a_lost_block_is_reported()
        {
            var b = new V7Builder();
            var rows = b.Add("rows", Docs("rows", 1, 5, 2500));
            b.Build();
            foreach (var i in new[] { 2, 3, 4 }) { b.Relink(rows[i], rows[2]); Array.Clear(b[rows[i].Page], 0, V7Image.PageSize); }
            var m = Issue2826_Fixture.UpgradeAny(b.ToArray()).Messages();
            foreach (var i in new[] { 3, 4, 5 }) m.Should().Contain(x => x.Contains($"(_id {i})"));
        }

        [Fact]
        public void Upper_link_to_an_entry_without_this_level_loses_nothing()
        {
            var image = new V7Image(false);
            var node = image.Chain(image.Indexes("integers")[0]).First(x => x.Levels > 1);
            var target = image.Chain(image.Indexes("strings")[0]).First(x => x.Levels == 1);
            image.Set(node.Page, node.NextOffset(1), target.Page);
            image.Set(node.Page, node.NextOffset(1) + 4, (ushort)target.Index);
            Issue2826_Fixture.Read(image).Lost.Should().BeEmpty();
        }

        [Fact]
        public void Neighbours_of_a_wrongly_linked_document_do_not_move()
        {
            var b = new V7Builder();
            var first = b.Add("a1", Docs("a1", 1, 1));
            var second = b.Add("a2", Docs("a2", 77, 2));
            b.Build().Relink(first[0], second[0]);
            Array.Clear(b[3], 0, V7Image.PageSize);
            Issue2826_Fixture.UpgradeAny(b.ToArray())["a1"].All(x => x["from"] == "a1").Should().BeTrue();
        }

        [Fact]
        public void Document_without_an_entry_on_a_foreign_page_does_not_move()
        {
            var b = new V7Builder();
            var first = b.Add("a1", Docs("a1", 1, 1));
            var second = b.Add("a2", Docs("a2", 1, 4));
            b.Build().Relink(first[0], second[1]);
            b.Set(second[0].NodePage, second[0].LinkOffset, Nowhere);
            Issue2826_Fixture.UpgradeAny(b.ToArray())["a1"].All(x => x["from"] == "a1").Should().BeTrue();
        }

        [Fact]
        public void One_damaged_entry_of_two_loses_nothing()
        {
            var b = new V7Builder();
            var rows = b.Add("rows", Docs("rows", 1, 2));
            b.Build().Set(rows[1].NodePage, rows[1].LinkOffset, Nowhere);
            Issue2826_Fixture.UpgradeAny(b.ToArray()).Ids("rows").Should().Equal(1, 2);
        }

        [Fact]
        public void Two_documents_with_the_wanted_id_are_ambiguous()
        {
            var b = new V7Builder();
            var rows = b.Add("rows", Enumerable.Range(1, 5).Select(i => new BsonDocument { ["_id"] = i, ["n"] = i }).ToArray());
            b.Build();
            foreach (var i in new[] { 1, 2 }) b.Set(rows[i].NodePage, rows[i].LinkOffset, Nowhere);
            b.Set(rows[2].Page, rows[2].BlockOffset + 8 + 4 + 5, 2u);
            var r = Issue2826_Fixture.UpgradeAny(b.ToArray());
            r["rows"].All(x => x["_id"] == x["n"]).Should().BeTrue();
            r.Messages().Should().Contain(x => x.Contains("(_id 2) was read at " + rows[1].Address)).And.Contain(x => x.StartsWith($"The document at {rows[2].Address} was read last: its _id is 2"));
        }

        [Fact]
        public void All_documents_of_a_large_page_are_reported()
        {
            var b = new V7Builder();
            var rows = b.Add("rows", Enumerable.Range(1, 150).Select(i => new BsonDocument { ["_id"] = i }).ToArray());
            b.Build();
            rows.Max(x => x.Index).Should().BeGreaterThan(64);
            Array.Clear(b[2], 0, V7Image.PageSize);
            var m = Issue2826_Fixture.UpgradeAny(b.ToArray()).Messages();
            foreach (var x in rows) m.Should().Contain(y => y.Contains($" {x.Address} (_id {x.Key})"));
        }

        private sealed class CountingStream : MemoryStream
        {
            public long Count;
            public CountingStream(byte[] bytes) : base(bytes) { }
            public override int Read(byte[] buffer, int offset, int count) { this.Count += count; return base.Read(buffer, offset, count); }
        }

        [Fact]
        public void Blocks_without_an_entry_read_one_large_document_a_few_times()
        {
            var b = new V7Builder();
            var large = b.Add("large", new BsonDocument { ["_id"] = 5, ["data"] = new byte[4_000_000] });
            var rows = b.Add("rows", Docs("rows", 1, 600));
            b.Build();
            foreach (var x in rows.Where((_, i) => i % 3 == 0)) { b.Set(x.Page, x.BlockOffset + 2, large[0].Extend); b.Set(x.NodePage, x.LinkOffset, Nowhere); }
            // each block with the chain is alone in it, so that the chain is not known to be shared
            ReadsAtMost(b, 20);
        }

        /// <summary>Many entries lead to one large document, and each could read it again</summary>
        [Theory]
        [InlineData("chain of three collections")]
        [InlineData("page of two collections")]
        [InlineData("refused chunk")]
        [InlineData("repeated key")]
        [InlineData("many collections")]
        public void Entries_with_one_key_read_one_large_document_a_few_times(string kind)
        {
            const int count = 300;
            var large = new BsonDocument { ["_id"] = 5, ["data"] = new byte[4_000_000] };
            var small = Enumerable.Repeat(new BsonDocument { ["_id"] = 5 }, count).ToArray();
            var b = new V7Builder();
            if (kind == "page of two collections")
            {
                var one = b.Add("aa", new[] { large }.Concat(small).ToArray());
                var two = b.Add("bb", small);
                b.Build();
                foreach (var x in one.Skip(1).Concat(two)) b.Relink(x, one[0]);
            }
            else if (kind == "refused chunk")
            {
                var chunks = b.Add("_chunks", new[] { large }.Concat(small).ToArray());
                b.Build();
                foreach (var x in chunks.Skip(1)) b.Relink(x, chunks[0]);
            }
            else if (kind == "many collections")
            {
                var target = b.Add("aa", large)[0];
                var others = Enumerable.Range(0, 59).Select(i => b.Add("c" + i, small[0], new BsonDocument { ["_id"] = 6 }, new BsonDocument { ["_id"] = 7 })[0]).ToList();
                b.Build();
                foreach (var x in others) b.Relink(x, target);
            }
            else if (kind == "repeated key")
            {
                var rows = b.Add("rows", new[] { small[0], large }.Concat(small).ToArray());
                b.Build();
                foreach (var x in rows.Skip(2)) b.Relink(x, rows[1]);
                b.Set(rows[100].NodePage, rows[100].LinkOffset + 6, Nowhere);
            }
            else
            {
                var chain = b.Add("aa", large)[0];
                var others = b.Add("bb", small[0]).Concat(b.Add("cc", small)).ToList();
                b.Build();
                foreach (var x in others) b.Set(x.Page, x.BlockOffset + 2, chain.Extend);
            }
            ReadsAtMost(b, 20);
        }

        private static void ReadsAtMost(V7Builder builder, int times)
        {
            var stream = new CountingStream(builder.ToArray());
            using (var reader = new FileReaderV7(new EngineSettings { DataStream = stream }, new List<FileReaderError>()))
            {
                reader.Open();
                foreach (var name in reader.GetCollections()) reader.GetDocuments(name).Count();
            }
            stream.Count.Should().BeLessThan(times * stream.Length);
        }
    }
}
