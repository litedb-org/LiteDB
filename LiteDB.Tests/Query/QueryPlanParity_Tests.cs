using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.QueryTest
{
    /// <summary>
    /// Compares the plan of every query in <see cref="QueryPlanCorpus"/> with the plans recorded from the
    /// planner before its LINQ was removed. The recording is the oracle: it was not produced by this planner.
    /// </summary>
    /// <remarks>
    /// After an intended plan change, set LITEDB_QUERY_PLANS to a file name, run this test, review the
    /// difference and replace Resources/QueryPlans.txt. LITEDB_QUERY_PLANS_ALL=1 writes the full product
    /// of predicates and shapes instead, to compare two builds by hand.
    /// </remarks>
    public class QueryPlanParity_Tests
    {
        [Fact]
        public void Every_query_keeps_its_recorded_plan()
        {
            var output = Environment.GetEnvironmentVariable("LITEDB_QUERY_PLANS");
            var exhaustive = output != null && Environment.GetEnvironmentVariable("LITEDB_QUERY_PLANS_ALL") == "1";
            var actual = Plans(exhaustive);
            if (output != null)
            {
                File.WriteAllText(output, string.Join("\n", actual) + "\n", new UTF8Encoding(false));
                return;
            }

            var expected = Recorded();
            actual.Count.Should().Be(expected.Count);
            for (var i = 0; i < expected.Count; i++) actual[i].Should().Be(expected[i]);
        }

        private static List<string> Plans(bool exhaustive)
        {
            var lines = new List<string>();
            foreach (var indexes in QueryPlanCorpus.IndexSets)
            {
                lines.Add("## " + string.Join(", ", indexes));
                using var db = QueryPlanCorpus.Open(indexes);
                QueryPlanCorpus.WithSnapshot(db, (snapshot, collation) =>
                {
                    foreach (var query in QueryPlanCorpus.Queries(indexes, exhaustive))
                        lines.Add(query.Key + " => " + QueryPlanCorpus.Describe(snapshot, query.Value(), collation));
                });
            }
            return lines;
        }

        private static List<string> Recorded()
        {
            var lines = new List<string>();
            using var stream = typeof(QueryPlanParity_Tests).Assembly
                .GetManifestResourceStream("LiteDB.Tests.Resources.QueryPlans.txt");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            for (var line = reader.ReadLine(); line != null; line = reader.ReadLine()) lines.Add(line);
            return lines;
        }
    }
}
