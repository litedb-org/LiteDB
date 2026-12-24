using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Utils;
using Xunit;

namespace LiteDB.Tests
{
    public class Reachability_Tests
    {
        private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;

        private static IDictionary Counters => (IDictionary)typeof(Reachability).GetField("_hits", Hidden).GetValue(null);

        // A 32-bit process aligns objects to 4 bytes only. A counter of 8 bytes can then lie across two cache lines,
        // where one atomic increment takes up to 130 microseconds on some processors, and these run for every document.
        [Fact]
        public void Counters_of_the_test_build_never_lie_across_two_cache_lines()
        {
            Reachability.Sometimes("test:size");
            Marshal.SizeOf(Counters["test:size"].GetType().GetElementType()).Should().BeLessOrEqualTo(4);

            var fields = typeof(BorrowedQueryDiagnostics).GetNestedType("Counters", BindingFlags.NonPublic).GetFields();
            fields.Should().NotBeEmpty();
            fields.Select(field => Marshal.SizeOf(field.FieldType)).Should().OnlyContain(size => size <= 4);
        }

        [Fact]
        public void Every_hit_is_counted()
        {
            Counters.Remove("test:count");
            Parallel.For(0, 10_000, _ => Reachability.Sometimes("test:count"));
            Reachability.Snapshot()["test:count"].Should().Be(10_000);
        }

        // A campaign asks whether a marker was hit, so a full counter must not start again at zero or turn negative.
        [Fact]
        public void Full_counter_stays_at_its_maximum()
        {
            Reachability.Sometimes("test:full");
            var counter = (Array)Counters["test:full"];
            counter.SetValue(int.MaxValue - 1, 0);

            for (var i = 0; i < 3; i++)
            {
                Reachability.Sometimes("test:full");
                Reachability.Snapshot()["test:full"].Should().Be(int.MaxValue);
            }

            Parallel.For(0, 10_000, _ => Reachability.Sometimes("test:full"));
            Reachability.Snapshot()["test:full"].Should().Be(int.MaxValue);
        }

        // Another thread can look between the increment and the correction.
        [Fact]
        public void Counter_that_passes_its_maximum_reads_as_hit()
        {
            Reachability.Sometimes("test:passing");
            ((Array)Counters["test:passing"]).SetValue(int.MinValue, 0);
            Reachability.Snapshot()["test:passing"].Should().Be(int.MaxValue);
        }
    }
}
