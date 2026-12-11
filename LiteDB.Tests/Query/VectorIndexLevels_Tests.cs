using System;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.QueryTest
{
    public partial class VectorIndex_Tests
    {
        [Fact]
        public void Every_service_draws_levels_from_one_process_wide_generator()
        {
            // A generator per service repeats its first draw whenever two are
            // seeded alike, which the .NET Framework clock seed does within a tick.
            var create = typeof(VectorIndexService).GetMethod("CreateLevelRandom", BindingFlags.NonPublic | BindingFlags.Static);
            VectorIndexService.LevelRandomFactory.Should().BeNull();
            var first = (Random)create.Invoke(null, null);
            create.Invoke(null, null).Should().BeSameAs(first);

            using var db = new LiteDatabase(":memory:");
            var docs = db.GetCollection<VectorDocument>("docs");
            docs.EnsureIndex("embedding_idx", "$.Embedding", new VectorIndexOptions(2, VectorDistanceMetric.Euclidean));
            // One engine call, and so one service, per document.
            for (var id = 1; id <= 64; id++) docs.Insert(new VectorDocument { Id = id, Embedding = new[] { (float)id, 1f } });
            var levels = InspectVectorIndex(db, "docs", (snapshot, collation, metadata) =>
                NodesById(snapshot, metadata).Values.Select(address =>
                    (int)snapshot.GetPage<VectorIndexPage>(address.PageID).GetNode(address.Index).LevelCount).ToArray());
            levels.Should().HaveCount(64);
            levels.Distinct().Count().Should().BeGreaterThan(1, "64 independent draws do not all give the same level");
        }
    }
}
