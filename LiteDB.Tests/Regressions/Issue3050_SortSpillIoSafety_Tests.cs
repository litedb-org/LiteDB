using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Regressions
{
    [Collection("IoSafety")]
    [Trait("Category", "IoSafety")]
    public class Issue3050_SortSpillIoSafety_Tests
    {
        [Fact]
        public void Sort_Spill_IO_Failure_Fails_Only_The_Query_And_Keeps_Engine_Usable()
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);

            var rows = db.GetCollection("rows");
            var docs = Enumerable.Range(1, 6000)
                .Select(i => new BsonDocument
                {
                    ["_id"] = i,
                    ["k"] = $"{6001 - i:D5}-" + new string('a', 195)
                });
            rows.Insert(docs);

            var previous = EngineState.SimulateSortSpillFail;
            var failedOnce = false;
            EngineState.SimulateSortSpillFail = _ =>
            {
                if (!failedOnce)
                {
                    failedOnce = true;
                    throw new IOException("No space left on device");
                }
            };

            try
            {
                Action act = () => rows.Query().OrderBy("k").ToList();
                act.Should().Throw<IOException>().WithMessage("No space left on device");
            }
            finally
            {
                EngineState.SimulateSortSpillFail = previous;
            }

            failedOnce.Should().BeTrue("the query must have spilled to SortDisk");

            // Same database remains usable for reads and writes.
            var first = rows.FindById(1);
            Assert.NotNull(first);
            first["_id"].AsInt32.Should().Be(1);

            rows.Insert(new BsonDocument
            {
                ["_id"] = 6001,
                ["k"] = "00000-" + new string('a', 195)
            });

            // A subsequent large spilling sort succeeds with exact count and ordering.
            var sorted = rows.Query().OrderBy("k").ToList();
            sorted.Should().HaveCount(6001);
            sorted[0]["_id"].AsInt32.Should().Be(6001);
            sorted[1]["_id"].AsInt32.Should().Be(6000);
            sorted[6000]["_id"].AsInt32.Should().Be(1);
        }
    }
}
