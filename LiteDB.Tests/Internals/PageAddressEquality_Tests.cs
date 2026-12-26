using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
#if NET8_0_OR_GREATER
using LiteDB.Tests;
#endif
using Xunit;

namespace LiteDB.Internals
{
    public class PageAddressEquality_Tests
    {
        // Segment 23 of a page and segment 0 of the next one have the same hash code, so a set has to compare them.
        private static readonly PageAddress[] _collisions = Enumerable.Range(0, 100)
            .SelectMany(page => new[] { new PageAddress((uint)page * 2, 23), new PageAddress((uint)page * 2 + 1, 0) })
            .ToArray();

        [Fact]
        public void Addresses_are_equal_only_when_page_and_index_are()
        {
            var address = new PageAddress(12, 3);

            foreach (var other in new[] { new PageAddress(12, 3), new PageAddress(12, 4), new PageAddress(13, 3), PageAddress.Empty })
            {
                var expected = other.PageID == 12 && other.Index == 3;

                address.Equals(other).Should().Be(expected);
                address.Equals((object)other).Should().Be(expected);
                EqualityComparer<PageAddress>.Default.Equals(address, other).Should().Be(expected);
                (address == other).Should().Be(expected);
            }

            Assert.Throws<InvalidCastException>(() => address.Equals((object)"12:03"));
        }

        [Fact]
        public void Addresses_with_equal_hash_codes_stay_apart()
        {
            _collisions[0].GetHashCode().Should().Be(_collisions[1].GetHashCode());

            new HashSet<PageAddress>(_collisions.Concat(_collisions)).Should().HaveCount(_collisions.Length);
        }

#if NET8_0_OR_GREATER
        [Fact]
        public void Looking_up_addresses_allocates_nothing()
        {
            var visited = new HashSet<PageAddress>(_collisions);
            var found = 0;
            void LookUp() { foreach (var address in _collisions) if (visited.Contains(address)) found++; }

            LookUp();
            // 7,200 bytes for the 300 comparisons of these 200 lookups while an address had to be boxed.
            ThreadAllocation.Measure(LookUp).Should().Be(0);
            found.Should().Be(_collisions.Length * 2);
        }
#endif
    }
}
