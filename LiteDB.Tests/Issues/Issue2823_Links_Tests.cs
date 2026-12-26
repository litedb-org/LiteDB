using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using FluentAssertions;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Damaged index entries of v4 files with repeated _ids. "0>2" is an entry 0 that leads to the document of entry 2,
    /// "0>x" to no document, "0>page1" to another page and "0>none" to nothing.
    /// </summary>
    [Collection(nameof(Issue2823_Tests))]
    public class Issue2823_Links_Tests
    {
        [Theory]
        [InlineData("1 2 2", 900, "1>x 0>2", "1 r0, 2 r2, 2 r1", "(_id 1) was read at r0", "(_id 2) was read at r1")]
        [InlineData("1 1 3 3", 900, "3>x 2>temp 0>2 1>2", "3 r2, 3 r3, 1 r0, 1 r1", ":3 (_id 3) was read at r2", ":4 (_id 3) was read at r3", ":1 (_id 1) was read at r0", ":2 (_id 1) was read at r1", "(_id 11) was read, but")]
        [InlineData("1 2 3 4", 900, "id2=2 0>1 1>page1", "1 r0, 4 r3, 2 r1, 2 r2", "(_id 1) was read at r0", "(_id 2) was read at r1", "at r2 was read last: its _id is 2")]
        [InlineData("1 2 3 3 5", 900, "key0=5 2>0 3>x 0>3", "2 r1, 5 r4, 3 r3, 1 r0, 3 r2", ":4 (_id 3) was read at r3", ":3 (_id 3) has _id 1", "at r2 was read last: its _id is 3", ":1 (_id 5) and another entry with the same key was not found")]
        [InlineData("1 2 2", 900, "1>0 0>x", "2 r2, 1 r0, 2 r1", "(_id 1) was read at r0", ":2 (_id 2) was read at r1")]
        [InlineData("1 2 3", 3900, "1>2 2>none", "1 r0, 2 r1", "(_id 2) was read at r1", "1 document(s) on page 4 were not copied", "The first is at r0 (_id 1)", "v4 counted 3 documents")]
        [InlineData("1 2 3 4", 20, "size2 index2=1", "1 r0, 3 r2, 4 r3", "(_id 3) was read at r1 (number 3", "(_id 2) at r1 cannot be read", "v4 counted 4 documents")]
        [InlineData("1 2 3 3", 20, "size2 index2=1", "1 r0, 3 r3, 3 r2", ":3 (_id 3) was read at r1 (number 3", "(_id 2) at r1 cannot be read", "v4 counted 4 documents")]
        [InlineData("1 2 2 2 2 3", 20, "index1=3", "1 r0, 2 r2, 2 r1, 2 r4, 3 r5, 2 r3", ":2 (_id 2) was read at r3 (number 4")]
        [InlineData("1 2 3 4 4", 20, "3>2 4>0", "1 r0, 2 r1, 3 r2, 4 r3, 4 r4", ":4 (_id 4) was read at r3", ":5 (_id 4) was read at r4")]
        [InlineData("1 2 3 4", 900, "0>x 1>0 2>1 3>2", "4 r3, 1 r0, 2 r1, 3 r2", "(_id 1) was read at r0", "(_id 2) was read at r1", "(_id 3) was read at r2", "(_id 4) was read at r3")]
        [InlineData("1 2 2 2 3", 20, "key1=2 id3=2 1>3 0>1 3>0 2>4 4>2", "2 r3, 1 r0, 2 r1, 2 r2, 3 r4", ":1 (_id 1) was read at r0", ":3 (_id 2) was read at r1", ":4 (_id 2) was read at r2", ":5 (_id 3) was read at r4")]
        [InlineData("1 1 1 2", 9000, "extend0=2 1>0 3>2", "1 r2, 2 r3, 1 r1", "(_id 2) was read at r3", "(_id 1) was read at r1", "no index of a known collection leads to them: r2 (_id 1)", "No data block leads to the extend pages of 1 document(s)", "v4 counted 4 documents")]
        [InlineData("1 1 1", 9000, "extend2=0", "1 r0, 1 r1", "(_id 1) and another entry with the same key at r2 cannot be read: its extend page", "One of them has the content of the other", "No data block leads to the extend pages of 1 document(s)", "v4 counted 3 documents")]
        public void Documents_arrive_once_and_the_report_names_the_right_entries(string ids, int size, string damages, string documents, params string[] rows)
        {
            var builder = new V7Builder();
            var entries = builder.Add("rows", ids.Split(' ').Select((x, i) => Issue2823_Damage_Tests.Document(int.Parse(x), "r" + i, size > 3000 && i % 2 == 1 ? 20 : size)).ToArray());
            var temp = damages.Contains("temp") ? builder.Add("temp", Issue2823_Damage_Tests.Document(11, "t", size)) : null;
            builder.Build();

            foreach (var damage in damages.Split(' ')) Damage(builder, entries, temp?[0], damage);

            var (docs, errors) = Issue2823_Damage_Tests.Read(builder);
            for (var i = 0; i < entries.Count; i++) errors = errors.Select(x => x.Replace(entries[i].Address + " ", "r" + i + " ")).ToList();

            string.Join(", ", docs["rows"]).Should().Be(documents);
            errors.Should().HaveCount(rows.Length);
            foreach (var row in rows) errors.Should().ContainSingle(x => x.Contains(row));
        }

        [Fact]
        public void Document_that_another_index_names_comes_before_one_with_a_damaged_id()
        {
            var builder = Issue2823_Damage_Tests.BuildWithSecondIndex(out var rows, size: 3900);
            Damage(builder, rows, null, "id1=3");
            builder.Set(rows[2].NodePage, rows[2].LinkOffset, rows[2].NodePage);

            var (docs, errors) = Issue2823_Damage_Tests.Read(builder);

            docs["rows"].Should().Equal("1 ann", "3 cid", "3 bob");
            errors.Should().Contain(x => x.Contains("(_id 3) was read through another index"))
                .And.Contain(x => x.StartsWith($"The document at {rows[1].Address} was read last: its _id is 3"));
        }

        [Fact]
        public void Document_that_was_found_is_not_lost_for_another_index_with_its_old_address()
        {
            var builder = Issue2823_Damage_Tests.BuildWithSecondIndex(out var rows);
            Damage(builder, rows, null, "index2=7");
            Issue2823_Damage_Tests.SetId(builder, rows[0], 2);

            var (docs, errors) = Issue2823_Damage_Tests.Read(builder);

            docs["rows"].Should().BeEquivalentTo("2 ann", "2 bob", "3 cid");
            errors.Should().ContainSingle(x => x.Contains("(_id 3) was read at")).And.NotContain(x => x.Contains("(key \"cid\")"));
        }

        [Fact]
        public void Document_of_another_collection_does_not_take_the_place_of_the_right_one()
        {
            var builder = Issue2823_Damage_Tests.BuildWithSecondIndex(out var rows, third: 2, other: Issue2823_Damage_Tests.Document(2, "dan"));
            builder.Relink(rows[2], rows[3]);

            var (docs, errors) = Issue2823_Damage_Tests.Read(builder);

            docs["rows"].Should().Equal("1 ann", "2 bob", "2 cid", "2 dan");
            docs["other"].Should().Equal("2 dan");
            errors.Should().Contain(x => x.StartsWith($"The document at {rows[3].Address} was read last") && x.Contains("it can belong to another one"));
        }

        [Fact]
        public void Document_that_arrived_is_not_reported_as_lost_because_another_block_has_its_number()
        {
            var builder = Issue2823_Damage_Tests.BuildWithSecondIndex(out var rows, second: 1);
            builder.Set(rows[0].Page, rows[0].BlockOffset, rows[2].Index);

            var (docs, errors) = Issue2823_Damage_Tests.Read(builder);

            docs["rows"].Should().BeEquivalentTo("1 ann", "1 bob", "3 cid");
            errors.Should().NotContain(x => x.Contains("(key \"cid\")"));
        }

        [Fact]
        public void Entry_of_two_blocks_is_not_reported_as_lost_if_both_arrive()
        {
            var builder = Issue2823_Damage_Tests.BuildWithSecondIndex(out var rows, second: 1, third: 1);
            Damage(builder, rows, null, "index1=0");
            Damage(builder, rows, null, "0>2");

            var (docs, errors) = Issue2823_Damage_Tests.Read(builder);

            docs["rows"].Should().BeEquivalentTo("1 ann", "1 bob", "1 cid");
            errors.Should().NotContain(x => x.Contains("(key \"ann\")"));
        }

        [Fact]
        public void Intact_chunk_with_the_number_of_a_damaged_one_is_not_lost()
        {
            var builder = new V7Builder();
            var chunks = builder.Add("_chunks", new[] { "f\\00000", "f\\00001", "f\\00002" }.Select(x => Issue2823_Damage_Tests.Document(x, x.Substring(6))).ToArray());
            builder.Build();
            builder[chunks[1].NodePage][chunks[1].LinkOffset - 6] = (byte)'x';
            Damage(builder, chunks, null, "index2=1");

            var (docs, errors) = Issue2823_Damage_Tests.Read(builder);

            docs["_chunks"].Select(x => x.Split(' ').Last()).Should().BeEquivalentTo("0", "1", "2");
            errors.Should().HaveCount(3).And.ContainSingle(x => x.Contains("(_id \"fx00001\") was not found"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Document_found_by_its_extend_page_does_not_hide_the_one_its_entry_leads_to(bool isRepeated)
        {
            var builder = new V7Builder();
            var rows = isRepeated
                ? builder.Add("rows", Issue2823_Damage_Tests.Document(5, "a", 5000), Issue2823_Damage_Tests.Document(5, "b", 5000), Issue2823_Damage_Tests.Document(7, "c", 5000), Issue2823_Damage_Tests.Document(8, "d", 20))
                : builder.Add("rows", Issue2823_Damage_Tests.Document(5, "a", 5000), Issue2823_Damage_Tests.Document(6, "c", 5000), Issue2823_Damage_Tests.Document(7, "b", 5000), Issue2823_Damage_Tests.Document(8, "d", 20));
            var other = builder.Add("other", Issue2823_Damage_Tests.Document(1, "o", 20), Issue2823_Damage_Tests.Document(2, "p", 20));
            var damaged = rows[isRepeated ? 2 : 1];
            builder.Build();
            builder.Set(other[0].NodePage, other[0].LinkOffset + 16, (ushort)77);
            builder.Set(damaged.Page, damaged.BlockOffset + 2, 0xFFFFFFu);
            builder.Relink(damaged, rows[isRepeated ? 1 : 2]);

            var (docs, errors) = Issue2823_Damage_Tests.Read(builder);

            docs["rows"].Should().BeEquivalentTo(isRepeated ? new[] { "5 a", "5 b", "7 c", "8 d" } : new[] { "5 a", "6 c", "7 b", "8 d" });
            errors.Should().ContainSingle(x => x.Contains($"was read from extend page {damaged.Extend}"));
        }

        [Fact]
        public void Large_document_is_not_read_again_for_each_entry_with_its_key()
        {
            const int count = 300;
            var builder = new V7Builder();
            var rows = builder.Add("rows", new[] { Issue2823_Damage_Tests.Document(1, "first", 20) }
                .Concat(Enumerable.Range(0, count).Select(x => Issue2823_Damage_Tests.Document(1, "r" + x, x == 0 ? 15000000 : 4100))).ToArray());
            var other = builder.Add("other", Issue2823_Damage_Tests.Document(1, "o", 20), Issue2823_Damage_Tests.Document(2, "p", 20));
            builder.Build();
            for (var i = 2; i <= count; i++) builder.Set(rows[i].Page, rows[i].BlockOffset + 2, rows[1].Extend);
            builder.Set(other[0].NodePage, other[0].LinkOffset + 16, (ushort)77);

            var watch = Stopwatch.StartNew();
            var (docs, _) = Issue2823_Damage_Tests.Read(builder);

            docs["rows"].Should().Contain("1 first");
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(6), "it takes 0.2 seconds, and 11 if each entry reads the document");
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public void Documents_that_many_collections_lead_to_have_at_most_two_copies(int entries)
        {
            const int documents = 40;
            var builder = new V7Builder();
            var all = Enumerable.Range(0, 12).Select(c => builder.Add("c" + c, Enumerable.Range(0, documents * entries)
                .Select(x => Issue2823_Damage_Tests.Document(x / entries, $"c{c} {x}", c == 0 && x % entries == 0 ? 3000 : 1)).ToArray())).ToList();
            builder.Build();
            foreach (var rows in all)
                for (var i = 0; i < rows.Count; i++) builder.Relink(rows[i], all[0][i / entries * entries]);

            var (docs, errors) = Issue2823_Damage_Tests.Read(builder);

            docs.Values.SelectMany(x => x).GroupBy(x => x).Should().HaveCount(documents).And.OnlyContain(x => x.Count() == 2);
            errors.Should().Contain(x => x.Contains("several other collections already have"));
        }

        private static void Damage(V7Builder builder, List<V7Builder.Entry> entries, V7Builder.Entry other, string damage)
        {
            var parts = damage.Split('>', '=');
            var entry = entries[int.Parse(parts[0].Substring(parts[0].Length - 1))];
            var target = parts.Last();

            if (damage.StartsWith("id")) Issue2823_Damage_Tests.SetId(builder, entry, uint.Parse(target));
            else if (damage.StartsWith("key")) builder.Set(entry.NodePage, entry.LinkOffset - 4, uint.Parse(target));
            else if (damage.StartsWith("size")) builder.Set(entries[entries.IndexOf(entry) - 1].Page, entries[entries.IndexOf(entry) - 1].BlockOffset + 8, 2147483647u);
            else if (damage.StartsWith("index")) builder.Set(entry.Page, entry.BlockOffset, ushort.Parse(target));
            else if (damage.StartsWith("extend")) builder.Set(entry.Page, entry.BlockOffset + 2, entries[int.Parse(target)].Extend);
            else if (target == "x") builder.Set(entry.NodePage, entry.LinkOffset + 4, (ushort)99);
            else if (target == "temp") builder.Relink(entry, other);
            else if (target.StartsWith("page")) builder.Set(entry.NodePage, entry.LinkOffset, uint.Parse(target.Substring(4)));
            else if (target == "none")
            {
                builder.Set(entry.NodePage, entry.LinkOffset, uint.MaxValue);
                builder.Set(entry.NodePage, entry.LinkOffset + 4, ushort.MaxValue);
            }
            else builder.Relink(entry, entries[int.Parse(target)]);
        }
    }
}
