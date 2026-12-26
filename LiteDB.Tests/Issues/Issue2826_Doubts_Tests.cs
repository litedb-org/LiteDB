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
    /// Damaged parts of a v4 file that disagree about the owner of a document, or that must not be used as evidence
    /// </summary>
    public class Issue2826_Doubts_Tests
    {
        private static BsonDocument[] Docs(string from, int count, int size = 10) =>
            Enumerable.Range(1, count).Select(i => new BsonDocument { ["_id"] = i, ["from"] = from, ["text"] = new string('x', size) }).ToArray();

        /// <summary>
        /// All ways to name one data page with up to seven entries of four collections, against a plain count
        /// </summary>
        [Fact]
        public void Owner_of_a_page_has_more_entries_than_all_others()
        {
            for (var length = 1; length <= 7; length++)
            {
                for (var number = 0; number < 1 << (2 * length); number++)
                {
                    var entries = Enumerable.Range(0, length).Select(i => (number >> (2 * i)) & 3).ToList();
                    var owners = new DataOwnersV7();

                    foreach (var entry in entries) owners.Add(entry, new AddressV7(9, 0), true);

                    if (owners.HasConflict != entries.Distinct().Count() > 1) throw new InvalidOperationException("conflict: " + string.Join(",", entries));

                    for (var collection = 0; collection < 4; collection++)
                    {
                        var own = entries.Count(x => x == collection);
                        var expected = own - (length - own) >= 2 ? DataOwnerV7.Same : own - (length - own) == 1 ? DataOwnerV7.Likely :
                            entries.GroupBy(x => x).Any(x => x.Count() * 2 > length) ? DataOwnerV7.Other : DataOwnerV7.Unknown;

                        if (owners.GetOwner(collection, 9) != expected) throw new InvalidOperationException($"{collection}: {expected} expected for {string.Join(",", entries)}");
                    }
                }
            }
        }

        /// <summary>
        /// The start of an index page is lost, and the first entry of the next one has no levels and a key that ends with the page.
        /// Its links would be behind the end of the page.
        /// </summary>
        [Theory]
        [InlineData(4038)]
        [InlineData(4044)]
        [InlineData(4046)]
        public void Neighbour_without_links_does_not_end_the_upgrade(int keyLength)
        {
            var tested = 0;

            // the entries next to each other are on different pages, so only the links to other pages can prove a page
            V7Builder Create(out List<V7Builder.Entry> rows)
            {
                var builder = new V7Builder { IsOrdered = false };
                rows = builder.Add("rows", Enumerable.Range(1, 60).Select(i => new BsonDocument { ["_id"] = i.ToString("0000") + new string('k', 400), ["from"] = "rows" }).ToArray());
                return builder.Build();
            }

            Create(out var all);

            for (var i = 0; i + 1 < all.Count; i++)
            {
                // the next one is the first of its page
                if (all[i].NodePage == all[i + 1].NodePage || all[i + 1].LinkOffset != 25 + 19 + 404) continue;

                var builder = Create(out var rows);
                Array.Clear(builder[rows[i].NodePage], 0, 25);
                builder[rows[i + 1].NodePage][25 + 2] = 0;
                builder.Set(rows[i + 1].NodePage, 25 + 16, (ushort)keyLength);

                var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

                result["rows"].Should().NotBeEmpty();
                if (result["rows"].Count < 60) result["_rebuild_errors"].Should().Contain(x => x["message"].AsString.Contains($"{result["rows"].Count} were read"));
                tested++;
            }

            tested.Should().BeGreaterThan(1);
        }

        /// <summary>
        /// The name of a collection is damaged in the header and in its page, and is then that of another collection
        /// </summary>
        [Fact]
        public void Two_pages_with_the_same_name_do_not_replace_each_other()
        {
            var builder = new V7Builder();
            builder.Add("a1", Docs("a1", 5));
            builder.Add("a2", Docs("a2", 5));
            builder.Build();
            foreach (var page in new[] { 0u, builder.CollectionPage(1) })
            {
                var content = builder[page];
                var position = Enumerable.Range(25, 200).Single(i => content[i] == 'a' && content[i + 1] == '2');
                content[position + 1] = (byte)'1';
            }

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["a1"].Should().HaveCount(5).And.OnlyContain(x => x["from"] == "a1");
            result["_rebuild_errors"].Should().Contain(x => x["message"].AsString.Contains("has the same name as page"));
        }

        [Fact]
        public void Equal_numbers_have_equal_hashes()
        {
            var values = new[] { double.NaN, BitConverter.Int64BitsToDouble(0x7FF8000000000001), BitConverter.Int64BitsToDouble(0x7FF0000000000001), -double.NaN, 0.0, -0.0, double.PositiveInfinity }
                .Select(x => new BsonValue(x)).ToList();

            foreach (var x in values)
            {
                foreach (var y in values.Where(y => IdComparerV7.Instance.Equals(x, y))) IdComparerV7.Instance.GetHashCode(x).Should().Be(IdComparerV7.Instance.GetHashCode(y));
            }

            IdComparerV7.Instance.Equals(values[0], values[1]).Should().BeTrue();
        }

        /// <summary>
        /// The source has rows of an older report, and their numbers leave no room
        /// </summary>
        [Theory]
        [InlineData(int.MaxValue)]
        [InlineData(int.MaxValue - 1)]
        [InlineData(7)]
        public void Report_is_added_to_an_old_one(int lastId)
        {
            var builder = new V7Builder();
            builder.Add("_rebuild_errors", new BsonDocument { ["_id"] = int.MinValue, ["message"] = "old" }, new BsonDocument { ["_id"] = lastId, ["message"] = "old" });
            var rows = builder.Add("rows", Docs("rows", 3, 9000));
            builder.Build();
            foreach (var row in rows) builder.Set(row.Extend, V7Image.NextPage, 1_000_000u);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["rows"].Should().HaveCount(3);
            result["_rebuild_errors"].Count(x => x["message"] == "old").Should().Be(2);
            result["_rebuild_errors"].Count.Should().BeGreaterThan(4);
        }
    }
}
