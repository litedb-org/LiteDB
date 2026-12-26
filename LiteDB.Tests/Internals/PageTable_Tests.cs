using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Internals
{
    /// <summary>
    /// The page order in the WAL is the enumeration order of a page table. To keep the log comparable with
    /// earlier versions, it is the order of the Dictionary it replaced after every sequence of changes.
    /// </summary>
    public class PageTable_Tests
    {
        [Theory]
        [InlineData(3, 1u)]
        [InlineData(6, 1u)]
        [InlineData(9, 1u)]
        [InlineData(40, 1u)]
        [InlineData(40, 256u)]
        [InlineData(700, 1u)]
        [InlineData(700, 65536u)]
        public void Contents_and_order_are_those_of_a_dictionary(int keys, uint spacing)
        {
            for (var seed = 1; seed <= 25; seed++)
            {
                var random = new Random(seed);
                var expected = new Dictionary<uint, int>();
                var table = new PageTable<int>();
                // Mostly additions first, then as many removals: both the growing and the reuse of slots.
                for (var i = 0; i < keys * 6; i++)
                {
                    var key = (uint)random.Next(keys) * spacing;
                    var action = random.Next(100);
                    if (action < (i < keys * 2 ? 85 : 50)) expected[key] = table[key] = i;
                    else if (action < 99) table.Remove(key).Should().Be(expected.Remove(key));
                    else
                    {
                        expected.Clear();
                        table.Clear();
                    }

                    if (table.Count != expected.Count || i % Math.Max(1, keys / 20) == 0) AssertEqual(table, expected, keys, spacing);
                }
                AssertEqual(table, expected, keys, spacing);
            }
        }

        private static void AssertEqual(PageTable<int> table, Dictionary<uint, int> expected, int keys, uint spacing)
        {
            table.Count.Should().Be(expected.Count);
            table.Keys.SequenceEqual(expected.Keys).Should().BeTrue();
            table.SequenceEqual(expected).Should().BeTrue();
            table.Values.Count.Should().Be(expected.Count);
            var values = new List<int>();
            foreach (var value in table.Values) values.Add(value);
            values.SequenceEqual(expected.Values).Should().BeTrue();
            var copy = new int[expected.Count + 1];
            table.Values.CopyTo(copy, 1);
            copy.Skip(1).SequenceEqual(expected.Values).Should().BeTrue();
            for (var i = 0u; i <= keys; i++)
            {
                var found = expected.TryGetValue(i * spacing, out var value);
                table.ContainsKey(i * spacing).Should().Be(found);
                table.TryGetValue(i * spacing, out var actual).Should().Be(found);
                actual.Should().Be(value);
                if (found) table[i * spacing].Should().Be(value);
            }
        }

        [Fact]
        public void The_page_after_a_removed_one_takes_its_place()
        {
            // A collection created on a reused page: the snapshot drops the page from its local pages after
            // it added the first index page, and the next page then precedes that index page in the WAL.
            var table = new PageTable<string> { [7] = "collection", [8] = "index" };
            table.Remove(7).Should().BeTrue();
            table[9] = "data";
            table[10] = "more";
            table.Values.Should().Equal("data", "index", "more");
        }

#if NET8_0_OR_GREATER
        // A Dictionary on .NET Framework refuses to go on after a removal and after Clear.
        [Theory]
        [InlineData(6)]
        [InlineData(12)]
        [InlineData(60)]
        public void A_table_that_changes_during_an_enumeration_behaves_like_a_dictionary(int keys)
        {
            int removals = 0, reused = 0, clears = 0;
            for (var seed = 1; seed <= 400; seed++)
            {
                var random = new Random(seed);
                var expected = new Dictionary<uint, int>();
                var table = new PageTable<int>();
                for (var i = 0; i < keys; i++) expected[(uint)i] = table[(uint)i] = i;
                for (var i = 0; i < keys / 3; i++)
                {
                    var key = (uint)random.Next(keys);
                    table.Remove(key).Should().Be(expected.Remove(key));
                }

                IEnumerator<KeyValuePair<uint, int>> pairs = expected.GetEnumerator(), tablePairs = table.GetEnumerator();
                IEnumerator<int> values = expected.Values.GetEnumerator(), tableValues = table.Values.GetEnumerator();
                while (true)
                {
                    var step = Step(pairs);
                    Step(tablePairs).Should().Be(step);
                    Step(tableValues).Should().Be(Step(values));
                    if (step == "end" || step == "changed") break;

                    var current = pairs.Current;
                    var action = random.Next(100);
                    if (action < 45)
                    {
                        // The current entry, or any other.
                        var key = action < 25 ? current.Key : (uint)random.Next(keys);
                        var removed = expected.Remove(key);
                        table.Remove(key).Should().Be(removed);
                        if (removed) removals++;
                    }
                    else if (action < 50)
                    {
                        // Takes the slot of the last removed entry, which can lie ahead of the enumeration.
                        var key = (uint)random.Next(keys, keys * 2);
                        if (expected.Count < keys) reused++;
                        expected[key] = table[key] = 1000;
                    }
                    else if (action < 52)
                    {
                        expected.Clear();
                        table.Clear();
                        clears++;
                    }
                    else if (expected.ContainsKey(current.Key)) expected[current.Key] = table[current.Key] = 2000;

                    // What was returned stays, whatever happened to its slot.
                    tablePairs.Current.Should().Be(current);
                    tableValues.Current.Should().Be(current.Value);
                }
                table.SequenceEqual(expected).Should().BeTrue();
            }
            new[] { removals, reused, clears }.Should().OnlyContain(x => x > 10);
        }

        private static string Step<TItem>(IEnumerator<TItem> items)
        {
            try { return items.MoveNext() ? items.Current.ToString() : "end"; }
            catch (InvalidOperationException) { return "changed"; }
        }
#endif

        [Fact]
        public void Misuse_fails_like_a_dictionary()
        {
            var table = new PageTable<int> { [1] = 10, [2] = 20 };
            Action missing = () => _ = table[3];
            missing.Should().Throw<KeyNotFoundException>();
            table.Remove(3).Should().BeFalse();
            // UnsynchronizedCopy takes a larger array then.
            Action small = () => table.Values.CopyTo(new int[1], 0);
            small.Should().Throw<IndexOutOfRangeException>();

            Action change = () => { foreach (var pair in table) table[pair.Key + 100] = 1; };
            change.Should().Throw<InvalidOperationException>();

            // Values can be replaced during an enumeration: the entries stay where they are.
            foreach (var pair in table) table[pair.Key] = pair.Value + 1;
            table[1].Should().Be(11);
        }
    }
}
