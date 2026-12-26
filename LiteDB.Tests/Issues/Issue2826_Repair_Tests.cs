using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Damage of the frame of a page that the rest of the page explains, and healthy files that only look damaged
    /// </summary>
    public class Issue2826_Repair_Tests
    {
        private const uint Nowhere = 1_000_000u;
        private const int HeaderCount = 101;

        private static BsonDocument[] Docs(string from, int first, int count, int size = 0) => Enumerable.Range(first, count)
            .Select(i => new BsonDocument { ["_id"] = i, ["from"] = from, ["data"] = new byte[size] }).ToArray();

        private static void Exchange(V7Builder builder, uint one, uint two)
        {
            var copy = (byte[])builder[one].Clone();

            builder[two].CopyTo(builder[one], 0);
            copy.CopyTo(builder[two], 0);
        }

        /// <summary>Bytes of a document with names that BsonDocument would take for the same</summary>
        private static byte[] Raw(params (string Name, int Value)[] fields)
        {
            var bytes = new List<byte>();

            foreach (var (name, value) in fields)
            {
                bytes.Add(0x10);
                bytes.AddRange(Encoding.UTF8.GetBytes(name + "\0"));
                bytes.AddRange(BitConverter.GetBytes(value));
            }

            bytes.Add(0);

            return BitConverter.GetBytes(bytes.Count + 4).Concat(bytes).ToArray();
        }

        [Theory]
        [InlineData("data type 0", "its type is 0")]
        [InlineData("data type 3", "its type is 3")]
        [InlineData("data type 77", "its type is 77")]
        [InlineData("data items 0", "its header counts 0")]
        [InlineData("data items 2", "its header counts 2")]
        [InlineData("data length", "the length of document 2 of 5")]
        [InlineData("data link", "document 2 of 5 is complete")]
        [InlineData("index type 4", "its type is 4")]
        [InlineData("index items 3", "its header counts 3")]
        [InlineData("index items 90", "its header counts 90")]
        [InlineData("index key", "the key length of entry 3 of 7")]
        [InlineData("index levels", "entry 3 of 7 has 9 levels")]
        [InlineData("name", "the length of its collection name")]
        [InlineData("collection type 5", "its type is 5")]
        public void One_damaged_value_of_a_page_loses_nothing(string damage, string message)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs("rows", 1, 5));
            builder.Add("other", Docs("other", 1, 5));
            builder.Build();

            var row = rows[1];
            var parts = damage.Split(' ');
            var value = parts.Length > 2 ? int.Parse(parts[2]) : 0;
            var page = parts[0] == "data" ? row.Page : parts[0] == "index" ? row.NodePage : builder.CollectionPage(0);

            switch (parts.Length > 1 ? parts[1] : parts[0])
            {
                case "type": builder[page][4] = (byte)value; break;
                case "items": builder.Set(page, V7Image.ItemCount, (ushort)value); break;
                case "length": builder[page][row.BlockOffset + 7] ^= 1; break;
                case "link": builder.Set(page, row.BlockOffset + 2, 5u); break;
                case "key": builder.Set(page, row.LinkOffset - 7, (ushort)260); break;
                case "levels": builder[page][row.LinkOffset - 21] = 9; break;
                case "name": builder[page][26] = 1; break;
            }

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 2, 3, 4, 5);
            result.Ids("other").Should().Equal(1, 2, 3, 4, 5);
            result.Messages().Should().ContainSingle().Which.Should().StartWith($"Page {page} was repaired: ").And.Contain(message);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void Lowered_number_of_collections_loses_none(int count)
        {
            var builder = new V7Builder();
            builder.Add("one", Docs("one", 1, 3));
            builder.Add("two", Docs("two", 1, 3));
            builder.Add("empty", new BsonDocument[0]);
            builder.Build()[0][HeaderCount] = (byte)count;

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("one").Should().Equal(1, 2, 3);
            result.Ids("two").Should().Equal(1, 2, 3);
            result.Messages().Should().Contain(x => x.Contains("there is more content than its header counts"));
            result.Messages().Should().Contain(x => x.StartsWith("Collection `empty` was read, because its page 4 was found"));
        }

        [Theory]
        [InlineData("index")]
        [InlineData("data")]
        [InlineData("extend")]
        [InlineData("collection")]
        public void Exchanged_pages_are_read_from_the_right_place(string pages)
        {
            // the ids are the same, so only the page headers tell the collections apart
            var builder = new V7Builder();
            var size = pages == "extend" ? 5000 : 10;
            var one = builder.Add("one", Docs("one", 1, 4, size))[0];
            var two = builder.Add("two", Docs("two", 1, 4, size))[0];
            builder.Build();

            if (pages == "index") Exchange(builder, one.NodePage, two.NodePage);
            if (pages == "data") Exchange(builder, one.Page, two.Page);
            if (pages == "extend") Exchange(builder, one.Extend, two.Extend);
            if (pages == "collection") Exchange(builder, builder.CollectionPage(0), builder.CollectionPage(1));

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            foreach (var name in new[] { "one", "two" })
            {
                result.Ids(name).Should().Equal(1, 2, 3, 4);
                result[name].Should().OnlyContain(x => x["from"] == name);
            }

            result.Messages().Should().ContainSingle().Which.Should().Contain("were exchanged, as both page headers tell");
        }

        [Fact]
        public void Documents_of_a_lost_collection_are_reported_by_its_index()
        {
            var builder = new V7Builder();
            var lost = builder.Add("aa", Docs("aa", 1, 3))[0];
            builder.Add("bb", Docs("bb", 1, 3));
            builder.Build();
            Array.Clear(builder[builder.CollectionPage(0)], 0, V7Image.PageSize);
            Array.Clear(builder[lost.Page], 0, V7Image.PageSize);
            builder[0][HeaderCount + 3] = 64; // the length of the first name

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("bb").Should().Equal(1, 2, 3);
            result.Messages().Should().ContainSingle(x => x.StartsWith($"3 document(s) of a collection that is unknown were not found on page {lost.Page}"))
                .Which.Should().Contain($"{lost.Address} for index entry").And.Contain("(_id 1)").And.Contain("(_id 3)");
        }

        [Fact]
        public void Extend_pages_without_a_data_block_are_reported()
        {
            // the link leads to a document with the same _id, and the page that would tell is lost
            var builder = new V7Builder();
            var other = builder.Add("aa", Docs("aa", 1, 1, 9000))[0];
            var row = builder.Add("bb", Docs("bb", 1, 1, 9000))[0];
            builder.Build().Set(row.Page, row.BlockOffset + 2, other.Extend);
            Array.Clear(builder[other.Page], 0, V7Image.PageSize);

            var messages = Issue2826_Fixture.UpgradeAny(builder.ToArray()).Messages();

            messages.Should().ContainSingle(x => x.StartsWith("No data block leads to the extend pages of 1 document(s)") && x.EndsWith($": {row.Extend} (_id 1)"));
            messages.Should().ContainSingle(x => x.StartsWith("1 document(s) of collection `bb` were read, but nothing but their own index entry confirms it"));
        }

        [Theory]
        [InlineData("00001 ")]
        [InlineData(" 00001")]
        [InlineData("+0001")]
        [InlineData("00001\0")]
        public void Chunk_id_that_v4_does_not_write_is_not_taken_for_another_one(string number)
        {
            var ids = new[] { "photo\\00000", "photo\\00001", "photo\\" + number };
            var builder = new V7Builder();
            builder.Add("_chunks", ids.Select(x => new BsonDocument { ["_id"] = x, ["data"] = new byte[9] }).ToArray());

            var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

            result["_chunks"].Select(x => x["_id"]["n"].AsInt32).Should().Equal(0, 1);
            result.Messages().Should().Contain(x => x.Contains("its _id is not the id of a file chunk"));
            result.Messages().Should().NotContain(x => x.Contains("nothing but their own index entry"));
        }

        [Fact]
        public void Chunk_with_a_damaged_key_is_copied()
        {
            var builder = new V7Builder();
            var rows = builder.Add("_chunks", Enumerable.Range(0, 4).Select(i => new BsonDocument { ["_id"] = $"photo\\{i:00000}", ["data"] = new byte[9] }).ToArray());
            builder.Build()[rows[1].NodePage][rows[1].LinkOffset - 3] = (byte)' ';
            builder[rows[2].NodePage][rows[2].LinkOffset - 12] = 9; // type of the key

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["_chunks"].Select(x => x["_id"]["n"].AsInt32).Should().BeEquivalentTo(new[] { 0, 1, 2, 3 });
        }

        [Theory]
        [InlineData("head", 0u)]
        [InlineData("head", 1u)]
        [InlineData("head", Nowhere)]
        [InlineData("tail", 0u)]
        [InlineData("tail", Nowhere)]
        [InlineData("free", 0u)]
        public void One_wrong_address_in_the_list_of_indexes_loses_nothing(string place, uint value)
        {
            var builder = new V7Builder();
            builder.Add("rows", Docs("rows", 1, 3));
            builder.Add("other", Docs("other", 1, 3));
            builder.Build();
            var head = 25 + 4 + 4 + 8 + 4 + 4 + 3 + 1;
            builder.Set(builder.CollectionPage(0), place == "head" ? head : place == "tail" ? head + 6 : head + 6 + 6 + 4 + 4 + 1, value);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 2, 3);
            result.Ids("other").Should().Equal(1, 2, 3);
            result.Messages().Should().HaveCount(place == "free" ? 0 : 1);
        }

        [Fact]
        public void Names_that_differ_only_in_case()
        {
            var documents = new[]
            {
                Raw(("_id", 1), ("_ID", 7), ("name", 1)),
                Raw(("_ID", 7), ("_id", 2), ("name", 1)),
                Raw(("_id", 3), ("name", 1), ("Name", 2)),
                Raw(("_id", 4), ("name", 1))
            };
            var builder = new V7Builder();
            builder.Add("rows", documents.Select((x, i) => new V7Builder.Entry { Key = i + 1, Document = x }).ToArray());

            var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

            result.Ids("rows").Should().Equal(1, 2, 3, 4);
            result.Messages().Should().ContainSingle().Which.Should().StartWith("3 document(s) of collection `rows` have fields whose names differ only in case");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Pages_that_an_undone_write_left_behind_are_reported_only_with_a_loss(bool isLost)
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs("rows", 1, 3));
            var tail = builder.Add("tail", Docs("rows", 4, 3))[0];
            builder.Build();

            // the second collection is not in the header, and its pages follow the last page
            builder[0][HeaderCount] = 1;
            Array.Clear(builder[0], 102 + 4 + 4 + 4, 4 + 4 + 4);
            Array.Clear(builder[builder.CollectionPage(1)], 4, V7Image.PageSize - 4);
            builder.Set(0, 59, tail.Page - 1);
            if (isLost) Array.Clear(builder[rows[2].Page], 0, V7Image.PageSize);

            var messages = Issue2826_Fixture.UpgradeAny(builder.ToArray()).Messages();

            if (isLost) messages.Should().Contain(x => x.Contains("are in use. This can also be the rest of an interrupted write"));
            else messages.Should().BeEmpty();
        }

        [Fact]
        public void Healthy_ids_that_differ_from_their_keys()
        {
            // v4 has local time in the index, so an hour that repeats is ambiguous
            var date = new DateTime(2020, 10, 25, 1, 30, 0, DateTimeKind.Utc);
            var ids = new BsonValue[] { 0.1m, 2.5m, date, date.AddDays(400), date.AddDays(800) };
            var entries = new[]
            {
                new V7Builder.Entry { Key = 0.1 },
                new V7Builder.Entry { Key = 2.5 },
                new V7Builder.Entry { Key = date, DateTicks = date.AddMinutes(60).Ticks },
                new V7Builder.Entry { Key = date, DateTicks = date.AddDays(400).AddMinutes(-30).Ticks },
                new V7Builder.Entry { Key = date, DateTicks = date.AddDays(800).AddMinutes(120).Ticks }
            };
            for (var i = 0; i < ids.Length; i++) entries[i].Document = BsonSerializer.Serialize(new BsonDocument { ["_id"] = ids[i] });
            var builder = new V7Builder();
            builder.Add("rows", entries);

            var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

            result["rows"].Select(x => x["_id"].Type).Should().Equal(ids.Select(x => x.Type));
            result.Messages().Should().BeEmpty();
        }

        [Fact]
        public void Indexes_do_not_depend_on_the_culture()
        {
            var culture = CultureInfo.CurrentCulture;

            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("tr-TR");

                var builder = new V7Builder { SecondIndex = "TITLE=LPAD($.title, 10, 'i')" };
                builder.Add("rows", Docs("rows", 1, 3));

                using (var reader = new FileReaderV7(new EngineSettings { DataStream = new MemoryStream(builder.Build().ToArray()) }, new List<FileReaderError>()))
                {
                    reader.Open();
                    reader.GetIndexes("rows").Should().ContainSingle().Which.Name.Should().Be("TITLE");
                }
            }
            finally
            {
                CultureInfo.CurrentCulture = culture;
            }
        }

        [Fact]
        public void File_without_collections_is_reported_once()
        {
            var builder = new V7Builder();
            builder.Add("rows", Docs("rows", 1, 3));
            builder.Build();
            builder[0][HeaderCount] = 0;
            Array.Clear(builder[0], 102, 12);
            Array.Clear(builder[builder.CollectionPage(0)], 0, V7Image.PageSize);
            var errors = new List<FileReaderError>();

            using (var reader = new FileReaderV7(new EngineSettings { DataStream = new MemoryStream(builder.ToArray()) }, errors))
            {
                reader.Open();
                reader.GetCollections().Should().BeEmpty();
                var count = errors.Count;
                count.Should().BeGreaterThan(0);
                reader.GetCollections().Should().BeEmpty();
                errors.Should().HaveCount(count);
            }
        }

        [Theory]
        [InlineData(0, "name", false)]
        [InlineData(0, "name", true)]
        [InlineData(0, "zero in the name", false)]
        [InlineData(0, "zero in the name", true)]
        [InlineData(1, "zero in the name", false)]
        public void One_damaged_index_entry_does_not_hide_the_others(int slot, string damage, bool withoutAddresses)
        {
            var image = new V7Image(false);
            var index = image.Indexes("integers")[slot];
            var page = image[image.CollectionPage("integers")];
            page[index.NameOffset + 1] = (byte)(damage == "name" ? 'x' : 0);
            if (withoutAddresses) Array.Clear(page, index.HeadOffset, 12);

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().BeEmpty();
            result.Errors.Should().Contain(x => x.StartsWith("The page of collection `integers` is damaged: ") && x.Contains($"entry {slot + 1} in its list of indexes is not valid"));
        }

        [Fact]
        public void Header_entry_that_leads_to_another_collection_is_not_used()
        {
            var builder = new V7Builder();
            builder.Add("aa", new BsonDocument { ["_id"] = 1, ["from"] = "aa" });
            builder.Add("bb", new BsonDocument { ["_id"] = 1, ["from"] = "bb" });
            builder.Build();

            // aa leads to the page of bb, and the name of bb has a wrong length
            builder.Set(0, HeaderCount + 7, builder.CollectionPage(1));
            builder.Set(0, HeaderCount + 11, 18u);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            foreach (var name in new[] { "aa", "bb" }) result[name].Should().ContainSingle().Which["from"].AsString.Should().Be(name);
            result.Messages().Should().Contain(x => x.StartsWith("Collection `aa` was read, because its page 2 was found"));
        }

        [Fact]
        public void Too_many_found_collections_do_not_end_the_upgrade()
        {
            var builder = new V7Builder();
            for (var i = 0; i < 200; i++) builder.Add("c" + i.ToString("000") + new string('a', 55), new BsonDocument { ["_id"] = i });
            builder.Add("x", new BsonDocument { ["_id"] = 1000 });

            // more names than a header has room for: it has three of them, and claims a fourth
            builder.Build(3)[0][HeaderCount] = 4;

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Count.Should().BeGreaterThan(30);
            result.Messages().Should().ContainSingle(x => x.Contains("which has no room for more collections"));

            // a short name that comes later still fits
            result.Ids("x").Should().Equal(1000);
        }

        [Fact]
        public void Document_that_grows_over_the_limit_is_a_loss()
        {
            // the elements of this array have no numbers as names, and this version writes them
            const int count = 2_000_000;
            var stream = new MemoryStream();
            var writer = new BinaryWriter(stream);
            var array = 4 + count * 2 + 1;
            writer.Write(4 + 9 + 1 + 5 + array + 1);
            writer.Write((byte)0x10);
            writer.Write(Encoding.ASCII.GetBytes("_id\0"));
            writer.Write(2);
            writer.Write((byte)4);
            writer.Write(Encoding.ASCII.GetBytes("data\0"));
            writer.Write(array);
            for (var i = 0; i < count; i++) writer.Write((ushort)0x000A);
            writer.Write((ushort)0);

            var builder = new V7Builder();
            builder.Add("rows", new V7Builder.Entry { Key = 1, Document = Raw(("_id", 1)) }, new V7Builder.Entry { Key = 2, Document = stream.ToArray() });

            var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

            result.Ids("rows").Should().Equal(1);
            result.Messages().Should().Contain(x => x.Contains("(_id 2)") && x.Contains("bytes in this version, and the limit is"));
        }

        [Fact]
        public void Too_large_document_with_a_damaged_key_is_refused_with_its_length()
        {
            var builder = new V7Builder();
            var row = builder.Add("rows", Docs("rows", 1, 1, 17_000_000))[0];
            builder.Build()[row.NodePage][row.LinkOffset - 5] = 200; // type of the key

            Action upgrade = () => Issue2826_Fixture.UpgradeAny(builder.ToArray());

            upgrade.Should().Throw<LiteException>().Which.Message.Should().Contain("and the limit of this version is");
        }
    }
}
