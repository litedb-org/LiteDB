using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.AotTestHost
{
    /// <summary>
    /// AOT_TEST_SHARD=i/n runs every n-th test class, starting with the i-th, in ordinal order of the class names,
    /// so n runs together cover the suite exactly once. A class stays whole, with its fixtures and shared state.
    /// </summary>
    internal static class Shard
    {
        internal const string Variable = "AOT_TEST_SHARD";

        internal static IEnumerable<T> Select<T>(IEnumerable<T> tests, Func<T, Type> testClass)
        {
            var value = Environment.GetEnvironmentVariable(Variable);
            if (string.IsNullOrEmpty(value)) return tests;

            var parts = value.Split('/');
            if (parts.Length != 2 || !int.TryParse(parts[0], out var index) || !int.TryParse(parts[1], out var count) ||
                count < 1 || index < 1 || index > count)
            {
                throw new ArgumentException($"{Variable} must be i/n with 1 <= i <= n, not '{value}'.");
            }

            var all = tests.ToList();
            var shardOf = all.Select(testClass).Distinct()
                .OrderBy(type => type.FullName, StringComparer.Ordinal)
                .Select((type, position) => (type, position))
                .ToDictionary(entry => entry.type, entry => entry.position % count);

            return all.Where(test => shardOf[testClass(test)] == index - 1);
        }
    }
}
