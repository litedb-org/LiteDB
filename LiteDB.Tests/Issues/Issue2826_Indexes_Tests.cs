using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// The list of indexes in a collection page of v4, and which of them the upgrade creates
    /// </summary>
    public class Issue2826_Indexes_Tests
    {
        private static BsonDocument[] Docs(int count, int size = 10) =>
            Enumerable.Range(1, count).Select(i => new BsonDocument { ["_id"] = i, ["n"] = i, ["text"] = new string('x', size) }).ToArray();

        /// <summary>
        /// Write other indexes behind the _id index of a collection. All use its entries.
        /// </summary>
        private static void SetIndexes(byte[] page, params (string Name, bool IsUnique)[] indexes)
        {
            var id = Encoding.ASCII.GetString(page).IndexOf("_id") + 3;
            var links = page.Skip(id + 1).Take(16).ToArray();
            var free = Enumerable.Repeat(new byte[] { 255, 255, 255, 255, 255, 255 }, 2).SelectMany(x => x).Concat(new byte[] { 255, 255, 255, 255 }).ToArray();

            using (var writer = new BinaryWriter(new MemoryStream(page)))
            {
                writer.BaseStream.Position = id + 17;

                for (var i = 0; i < 15; i++)
                {
                    var name = Encoding.UTF8.GetBytes(i < indexes.Length ? indexes[i].Name : "");
                    writer.Write(name.Length);
                    writer.Write(name);
                    writer.Write(i < indexes.Length && indexes[i].IsUnique);
                    writer.Write(i < indexes.Length ? links : free);
                }
            }
        }

        private static Dictionary<string, List<BsonDocument>> UpgradeWith(params (string Name, bool IsUnique)[] indexes)
        {
            var builder = new V7Builder();
            builder.Add("rows", Docs(10));
            builder.Build();
            SetIndexes(builder[builder.CollectionPage(0)], indexes);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().BeEquivalentTo(Enumerable.Range(1, 10));
            return result;
        }

        /// <summary>
        /// v5 creates no second index on the _id, so its name is free
        /// </summary>
        [Fact]
        public void Second_index_on_the_id_does_not_take_a_name() =>
            UpgradeWith(("id=$._id", false), ("i_d=$.n", false)).Messages().Should().NotContain(x => x.Contains("has the name"));

        [Theory]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        public void Two_indexes_with_one_new_name_are_both_created(bool isFirstUnique, bool isSecondUnique)
        {
            var builder = new V7Builder();
            builder.Add("rows", Docs(1));
            builder.Build();
            SetIndexes(builder[builder.CollectionPage(0)], ("ab=$.n", isFirstUnique), ("a_b=$.n", isSecondUnique));

            using (var reader = new TempReader(builder.ToArray()))
            {
                reader.Reader.GetIndexes("rows").Select(x => (x.Name, x.Unique)).Should().Equal(("ab", isFirstUnique), ("ab_2", isSecondUnique));
                reader.Errors.Should().ContainSingle(x => x.Message == "Index `a_b` of collection `rows` has the name `ab_2` in this version");
            }
        }

        /// <summary>
        /// Compiling expressions of this size would take a minute. These have a wrong end, which is found much faster.
        /// </summary>
        [Fact]
        public void Many_complex_indexes_are_refused()
        {
            var indexes = Enumerable.Range(0, 100).SelectMany(collection => Enumerable.Range(0, 6).Select(i => $"i{i}=$.a+{collection * 6 + i}{string.Concat(Enumerable.Repeat("+1", 250))}+")).ToList();
            var builder = new V7Builder();
            for (var i = 0; i < 100; i++) builder.Add("c" + i, Docs(1));
            builder.Build();
            for (var i = 0; i < 100; i++) SetIndexes(builder[builder.CollectionPage(i)], indexes.Skip(i * 6).Take(6).Select(x => (x, false)).ToArray());

            using (var reader = new TempReader(builder.ToArray()))
            {
                var names = reader.Reader.GetCollections().ToList();
                var created = names.Sum(x => reader.Reader.GetIndexes(x).Count());

                names.Should().HaveCount(100);
                created.Should().Be(0);
                reader.Errors.Count(x => x.Message.Contains("too many complex expressions")).Should().BeInRange(580, 598);
            }
        }

        [Fact]
        public void Refused_expression_is_checked_once()
        {
            var check = new IndexCheckV7();
            var index = new CollectionIndexV7 { Name = "n", Expression = "$.a + (1 LIKE 2)" };

            check.TryCheck("n", index, out _, out var first).Should().BeFalse();
            check.TryCheck("n", index, out _, out var second).Should().BeFalse();
            second.Should().NotBeNullOrEmpty().And.BeSameAs(first);
        }

        private sealed class TempReader : IDisposable
        {
            private readonly TempFile _file = new TempFile();
            public readonly List<FileReaderError> Errors = new List<FileReaderError>();
            public readonly FileReaderV7 Reader;

            public TempReader(byte[] bytes)
            {
                File.WriteAllBytes(_file.Filename, bytes);
                Reader = new FileReaderV7(new EngineSettings { Filename = _file.Filename }, Errors);
                Reader.Open();
            }

            public void Dispose()
            {
                Reader.Dispose();
                _file.Dispose();
            }
        }

        /// <summary>
        /// The content of a collection page was written again one sector further on. All of the list is there.
        /// </summary>
        [Fact]
        public void Moved_list_of_indexes_is_read()
        {
            var builder = new V7Builder();
            builder.Add("rows", Docs(1));
            builder.Build();
            var page = builder[builder.CollectionPage(0)];
            SetIndexes(page, Enumerable.Range(1, 15).Select(i => ($"index{i:d2}=UPPER($.field{i:d2})", false)).ToArray());
            var moved = (byte[])page.Clone();
            Buffer.BlockCopy(page, 0, moved, 512, page.Length - 512);

            var read = new PageV7(builder.CollectionPage(0), moved);

            read.Indexes.Select(x => x.Slot).Should().Equal(Enumerable.Range(0, 16));
            read.Indexes[15].Name.Should().Be("index15");
        }

        /// <summary>
        /// Any content is possible in an extend page, but the header tells that this is a collection
        /// </summary>
        [Fact]
        public void Collection_page_with_the_type_of_an_extend_page_is_read()
        {
            var builder = new V7Builder();
            builder.Add("rows", Docs(20));
            builder.Build();
            var page = builder[builder.CollectionPage(0)];
            page[4] = 5;
            Array.Clear(page, 9, 40);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().BeEquivalentTo(Enumerable.Range(1, 20));
            result.Messages().Should().NotBeEmpty();
        }

        /// <summary>
        /// The wrong length of the first block leads into the second document, and what is there looks like a block up to the end
        /// </summary>
        [Fact]
        public void Wrong_length_that_ends_at_a_possible_block_does_not_hide_the_next_document()
        {
            var builder = new V7Builder();
            var docs = Docs(2, 100);
            // index 257, a page in the file format of v4, and a length up to the zeros behind the last document
            var part = new byte[] { 1, 1, 1, 1, 1, 1, 208, 7 };
            docs[1]["data"] = part.Concat(new byte[1000]).ToArray();
            var rows = builder.Add("rows", docs);
            builder.Build();
            var page = builder[rows[0].Page];
            var start = Enumerable.Range(0, page.Length - 8).First(i => page.Skip(i).Take(8).SequenceEqual(part));
            BitConverter.GetBytes((ushort)(start - rows[0].BlockOffset - 8)).CopyTo(page, rows[0].BlockOffset + 6);
            Array.Clear(page, rows[0].BlockOffset + 8, 8);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(2);
            result.Messages().Should().Contain(x => x.Contains("the lengths of two documents are not valid"));
        }

        /// <summary>
        /// v4 has each name once, so the end of the list was moved out of it
        /// </summary>
        [Fact]
        public void Repeated_index_is_reported() =>
            UpgradeWith(("n=$.n", false), ("text=$.text", false), ("n=$.n", false)).Messages().Should().ContainSingle(x => x.Contains("more than once"));

        [Theory]
        [InlineData("a_b.c-$d", false)]
        [InlineData("a|+ b", true)]
        [InlineData("Items[*].Name", false, "=$.Items[*].Name")] // of v3, written again by v4
        [InlineData("Items[*].Name", false, "")] // of v3
        public void Impossible_name_of_an_index_is_reported(string name, bool isReported, string expression = "=$.n") =>
            UpgradeWith((name + expression, false)).Messages().Any(x => x.Contains("v4 does not allow the one in the file")).Should().Be(isReported);

        [Fact]
        public void Many_ordinary_indexes_are_created()
        {
            var builder = new V7Builder();
            for (var i = 0; i < 80; i++) builder.Add("c" + i, Docs(1));
            builder.Build();
            for (var i = 0; i < 80; i++) SetIndexes(builder[builder.CollectionPage(i)], Enumerable.Range(0, 15).Select(x => ($"i{x}=IIF(IS_NULL($.x.f{i * 15 + x}), '', LOWER($.y.name))", false)).ToArray());

            using (var reader = new TempReader(builder.ToArray()))
            {
                reader.Reader.GetCollections().ToList().Sum(x => reader.Reader.GetIndexes(x).Count()).Should().Be(1200);
                reader.Errors.Should().BeEmpty();
            }
        }

        /// <summary>
        /// The values that v4 writes behind the list moved into the zeros in front of them
        /// </summary>
        [Fact]
        public void List_of_indexes_that_moved_to_the_front_is_read()
        {
            var builder = new V7Builder();
            builder.Add("rows", Docs(20));
            builder.Build();
            var page = builder[builder.CollectionPage(0)];
            page[4072] = 1;
            Buffer.BlockCopy(page, 12, page, 8, page.Length - 12);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().BeEquivalentTo(Enumerable.Range(1, 20));
            result.Messages().Should().NotBeEmpty();
        }

        /// <summary>
        /// One changed bit in an encrypted page damages 16 bytes, and one bit in the next 16
        /// </summary>
        [Fact]
        public void Block_between_two_damaged_ones_is_read()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(20, 5000));
            builder.Build();
            var page = builder[rows[0].Page];
            for (var i = 0; i < 16; i++) page[rows[4].BlockOffset + i] ^= 0x5a;
            page[rows[7].BlockOffset + 7] ^= 1;

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Contain(Enumerable.Range(1, 4)).And.Contain(7).And.Contain(Enumerable.Range(9, 12));
        }

        /// <summary>
        /// The same, but the changed bit is in the zeros behind the last document
        /// </summary>
        [Theory]
        [InlineData(14)]
        [InlineData(500)]
        [InlineData(4095)]
        public void Last_block_between_damage_and_a_changed_bit_is_read(int changed)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(2, 5000));
            builder.Build();
            var page = builder[rows[0].Page];
            for (var i = 0; i < 7; i++) page[rows[0].BlockOffset + i] ^= 0x5a;
            page[Math.Min(rows[1].BlockOffset + changed, page.Length - 1)] = 1;

            Issue2826_Fixture.UpgradeAny(builder.ToArray()).Ids("rows").Should().Contain(2);
        }

        /// <summary>
        /// The old documents of a page were deleted, so it has few blocks with high indexes
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(5)]
        [InlineData(10)]
        public void Damaged_block_does_not_hide_others_with_high_indexes(int damaged)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(20, 5000));
            builder.Build();
            for (var i = 0; i < 20; i++)
            {
                BitConverter.GetBytes((ushort)(100 + i)).CopyTo(builder[rows[i].Page], rows[i].BlockOffset);
                BitConverter.GetBytes((ushort)(100 + i)).CopyTo(builder[rows[i].NodePage], rows[i].LinkOffset + 4);
            }
            for (var i = 0; i < 16; i++) builder[rows[damaged].Page][rows[damaged].BlockOffset + i] ^= 0x5a;
            builder[rows[damaged].Page][rows[damaged].BlockOffset + 15] = 0x10; // the type of an Int32, in front of an intact block

            Issue2826_Fixture.UpgradeAny(builder.ToArray()).Ids("rows").Count().Should().BeGreaterOrEqualTo(18);
        }

        /// <summary>
        /// The end of the name "count", its zero and a number have the form of a block that names an extend page
        /// </summary>
        [Theory]
        [InlineData("long", 1)]
        [InlineData("int", 1)]
        [InlineData("decimal", 1)]
        [InlineData("date", 1)]
        [InlineData("nested", 0)]
        [InlineData("nested", 1)]
        [InlineData("array", 0)]
        [InlineData("array", 1)]
        [InlineData("empty", 1)]
        public void Number_in_a_damaged_document_is_not_a_block(string kind, int damaged)
        {
            BsonValue Number(int number) =>
                kind == "long" ? (long)number :
                kind == "int" ? number :
                kind == "decimal" ? new decimal(number, 0, 0, false, 0) :
                kind == "date" ? new BsonValue(BsonValue.UnixEpoch.AddMilliseconds(number)) :
                kind == "empty" ? new BsonArray() :
                kind == "nested" ? new BsonDocument { ["number"] = number } :
                (BsonValue)new BsonArray(3, number);

            var builder = new V7Builder();
            List<V7Builder.Entry> rows = null;
            var number = 0;

            // the first run tells the number of the extend page
            for (var i = 0; i < 2; i++)
            {
                builder = new V7Builder();
                var large = builder.Add("large", Docs(1, 5000));
                rows = builder.Add("rows", Docs(2).Select(x => { x["count"] = Number(number); return x; }).ToArray());
                builder.Add("others", Docs(1)); // an empty array has 5 bytes, so the extend page has to be page 5
                builder.Build();
                number = (int)large[0].Extend;
            }

            number.Should().Be(5);

            for (var i = 0; i < 16; i++) builder[rows[damaged].Page][rows[damaged].BlockOffset + i] ^= 0x5a;

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("large").Should().Equal(1);
            result.Messages().Should().NotContain(x => x.Contains("has the same extend page"));
        }

        [Theory]
        [InlineData("First Name")]
        [InlineData("price/unit")]
        [InlineData("a*b")]
        [InlineData("a[0]")]
        [InlineData("n\n")]
        public void Index_of_v3_on_a_field_that_is_no_path_is_reported(string field) =>
            UpgradeWith((field, true)).Messages().Should().ContainSingle(x => x.Contains("its field is not valid"));

        [Theory]
        [InlineData("text")]
        [InlineData(double.NaN)]
        [InlineData(1e300)]
        public void Report_is_added_to_a_collection_of_the_source_with_its_name(object id)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(10));
            builder.Add("_rebuild_errors", new BsonDocument { ["_id"] = new BsonValue(id), ["message"] = "own" });
            builder.Build();
            builder[rows[4].Page][rows[4].BlockOffset + 8] ^= 1;

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["_rebuild_errors"].Should().Contain(x => x["message"] == "own");
            result["_rebuild_errors"].Count.Should().BeGreaterThan(1);
        }
    }
}
