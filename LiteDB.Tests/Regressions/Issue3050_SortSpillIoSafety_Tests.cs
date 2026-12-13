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
            InsertRows(rows);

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
            rows.Query().OrderBy("k").ToList().Select(row => row["_id"].AsInt32)
                .Should().Equal(Enumerable.Range(1, 6001).Reverse());

            // Committed data survives a close and a fresh open after the scratch failure.
            db.Dispose();
            using var reopened = new LiteDatabase(file.Filename);
            reopened.GetCollection("rows").Query().OrderBy("k").ToList().Select(row => row["_id"].AsInt32)
                .Should().Equal(Enumerable.Range(1, 6001).Reverse());
        }

        [Fact]
        public void Sort_Spill_Retries_Opening_The_Writer_After_A_Transient_Failure()
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            var rows = db.GetCollection("rows");
            InsertRows(rows);

            var scratchPath = FileHelper.GetTempFile(file.Filename);
            using (new FileStream(scratchPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                Action sort = () => rows.Query().OrderBy("k").ToList();
                var failure = sort.Should().Throw<IOException>().Which;
                EngineState.IsSortScratchFailure(failure).Should().BeTrue();
            }

            rows.Query().OrderBy("k").ToList().Select(row => row["_id"].AsInt32)
                .Should().Equal(Enumerable.Range(1, 6000).Reverse());

            db.Dispose();
            File.Exists(scratchPath).Should().BeFalse();

            // Committed data survives a close and a fresh open after the transient open failure.
            using var reopened = new LiteDatabase(file.Filename);
            reopened.GetCollection("rows").Query().OrderBy("k").ToList().Select(row => row["_id"].AsInt32)
                .Should().Equal(Enumerable.Range(1, 6000).Reverse());
        }

        private static void InsertRows(ILiteCollection<BsonDocument> rows)
        {
            rows.Insert(Enumerable.Range(1, 6000)
                .Select(i => new BsonDocument
                {
                    ["_id"] = i,
                    ["k"] = $"{6001 - i:D5}-" + new string('a', 195)
                }));
        }
    }
}
