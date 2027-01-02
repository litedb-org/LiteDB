using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Utils;
using Xunit;

namespace LiteDB.Tests
{
    public class SplitCounter_Tests
    {
        private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private sealed class Owner { internal SplitCounter Counter; }

        private static Owner At(int high, int low)
        {
            object counter = new SplitCounter();
            typeof(SplitCounter).GetField("_high", Hidden).SetValue(counter, high);
            typeof(SplitCounter).GetField("_low", Hidden).SetValue(counter, low);
            return new Owner { Counter = (SplitCounter)counter };
        }

        private static Owner At(long count) => At((int)(count >> 31), unchecked((int)count));

        [Theory]
        [InlineData(0L)]
        [InlineData(1L << 31)]
        [InlineData(1L << 32)]
        [InlineData(3L << 31)]
        [InlineData(1L << 40)]
        public void Count_goes_on_past_the_limit_of_its_parts(long limit)
        {
            var start = Math.Max(0, limit - 3);
            var owner = At(start);
            for (var i = 0; i < 6; i++)
            {
                owner.Counter.Value.Should().Be(start + i);
                owner.Counter.Increment();
            }
            owner.Counter.Should().Be(At(start + 6).Counter); // the carry is stored: a reader makes up for one step only
        }

        // Between the two increments of a carry, a reader must not see the count 2^31 or 2^32 lower.
        [Theory]
        [InlineData(0, int.MinValue, 1L << 31)]
        [InlineData(0, int.MinValue + 5, (1L << 31) + 5)]
        [InlineData(1, 0, 1L << 32)]
        [InlineData(2, int.MinValue, 3L << 31)]
        public void Count_is_right_while_another_thread_carries(int high, int low, long count)
        {
            At(high, low).Counter.Value.Should().Be(count);
        }

        [Theory]
        [InlineData(1L << 31)]
        [InlineData(1L << 32)]
        public void Parallel_counting_past_a_limit_is_exact_and_never_goes_back(long limit)
        {
            const int threads = 4, each = 50_000;
            var start = limit - threads * each / 2;
            var owner = At(start);
            var done = 0;
            var backward = 0L;
            using var reading = new ManualResetEventSlim();
            var reader = Task.Run(() =>
            {
                var last = start;
                while (Volatile.Read(ref done) == 0)
                {
                    var now = owner.Counter.Value;
                    if (now < last) backward = last - now;
                    last = now;
                    reading.Set();
                }
            });

            reading.Wait();
            Parallel.For(0, threads, _ => { for (var i = 0; i < each; i++) owner.Counter.Increment(); });
            Volatile.Write(ref done, 1);
            reader.Wait();

            owner.Counter.Should().Be(At(start + threads * each).Counter);
            backward.Should().Be(0);
        }

        [Fact]
        public void Database_reports_its_cache_hits_as_a_64_bit_number()
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("docs");
            col.Insert(new BsonDocument { ["_id"] = 1 });

            BsonValue Hits() => db.GetCollection("$database").Query().First()["cache"]["hits"];
            var before = Hits();
            for (var i = 0; i < 10; i++) col.FindById(1);

            before.Type.Should().Be(BsonType.Int64);
            Hits().AsInt64.Should().BeGreaterOrEqualTo(before.AsInt64 + 10);
        }

        // Atomic operations on 64-bit numbers are slow by chance in a 32-bit process. These types run for every page,
        // document or query. An operation in rarely used code belongs into another type.
        [Fact]
        public void Code_that_runs_often_has_no_atomic_operation_on_a_64_bit_number()
        {
#if NET8_0_OR_GREATER
            if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported) return; // Native AOT has no IL to read
#endif
            Atomic64(typeof(DiskService)).Should().NotBeEmpty("the search must find the ones that are allowed");

            var often = new List<Type>
            {
                typeof(MemoryCache), typeof(SplitCounter), typeof(SharedPageReads), typeof(PageFramePool), typeof(PageBuffer), typeof(DiskReader),
                typeof(BasePage), typeof(Snapshot), typeof(TransactionService), typeof(DataService), typeof(IndexService),
#if NET8_0_OR_GREATER
                typeof(LiteDB.Client.Shared.MeasuredSharedReader), typeof(LiteDB.Client.Coordinated.CoordinatorClient),
#endif
            };
            often.SelectMany(Atomic64).Should().BeEmpty();
            Atomic64(typeof(SortDisk)).Should().NotContain(call => call.Contains(nameof(SortDisk.HasSpilled)), "a Shared read asks for it; taking a container is rare");
        }

        private static IEnumerable<string> Atomic64(Type type)
        {
            foreach (var nested in type.GetNestedTypes(Hidden).SelectMany(Atomic64)) yield return nested;

            foreach (var method in type.GetMethods(Hidden | BindingFlags.DeclaredOnly).Cast<MethodBase>().Concat(type.GetConstructors(Hidden)))
            {
                var code = method.GetMethodBody()?.GetILAsByteArray() ?? Array.Empty<byte>();
                for (var i = 0; i + 4 < code.Length; i++)
                {
                    // A call (0x28) of a method of another assembly (table 0x0A).
                    if (code[i] != 0x28 || code[i + 4] != 0x0A) continue;
                    MethodBase target;
                    try { target = type.Module.ResolveMethod(BitConverter.ToInt32(code, i + 1), Arguments(type), method.IsGenericMethod ? method.GetGenericArguments() : null); }
                    catch (ArgumentException) { continue; } // these bytes were something else
                    if (target.DeclaringType != typeof(Interlocked) && target.DeclaringType != typeof(Volatile)) continue;
                    var place = target.GetParameters().FirstOrDefault()?.ParameterType.GetElementType();
                    if (place == typeof(long) || place == typeof(ulong) || place == typeof(double)) yield return $"{type.Name}.{method.Name}: {target.Name}";
                }
            }
        }

        private static Type[] Arguments(Type type) => type.IsGenericType ? type.GetGenericArguments() : null;
    }
}
