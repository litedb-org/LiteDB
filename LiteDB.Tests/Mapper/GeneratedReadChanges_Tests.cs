using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Mapper
{
    /// <summary>
    /// Entities that are read without documents follow the rules of ordinary queries: for rows that change while they
    /// are read, for dates of a repeated local hour and for parameters without a value.
    /// </summary>
    [Collection(LocalZoneCollection.Collection)]
    public class GeneratedReadChanges_Tests
    {
        public static IEnumerable<object[]> Loops() =>
            from mode in new[] { CompactStorageMode.Legacy, CompactStorageMode.Compact }
            from query in new[] { "all", "index", "filter", "sort", "sort and filter" }
            select new object[] { mode, query };

        [Theory]
        [MemberData(nameof(Loops))]
        public void Loop_that_changes_its_rows_returns_the_same_entities_as_with_documents(CompactStorageMode mode, string query)
        {
            string[] Loop(bool direct)
            {
                using var file = new TempFile();
                using var db = GeneratedRead_Tests.Open(mode, direct, file.Filename);
                var records = db.GetGeneratedCollection<ReadRecord>("records");
                records.EnsureIndex("Ratio");
                records.Insert(Enumerable.Range(1, 60).Select(ReadRecord.Create));
                var rows = query switch
                {
                    "all" => records.Query().ToEnumerable(),
                    "index" => records.Query().Where("Ratio >= 0.5").ToEnumerable(),
                    "filter" => records.Query().Where("Amount > 5 AND Flag = true").ToEnumerable(),
                    "sort" => records.Query().OrderBy("Name").ToEnumerable(),
                    _ => records.Query().Where("Score > 2").OrderBy("Amount").ToEnumerable()
                };

                db.BeginTrans().Should().BeTrue();
                // the loop must read a write snapshot
                records.Update(Changed(1, 9)).Should().BeTrue();
                var seen = new List<string>();
                foreach (var row in rows)
                {
                    seen.Add(row.Describe());
                    if (seen.Count > 200) break;
                    // a later row changes its keys, one grows out of its page, one goes, and its place is used again
                    if (row.Id + 1 <= 60 && row.Id % 5 == 1) records.Update(Changed(row.Id + 1, row.Id % 9));
                    if (row.Id + 2 <= 60 && row.Id % 5 == 2) records.Delete(row.Id + 2);
                    if (row.Id % 5 == 3) records.Insert(ReadRecord.Create(1000 + row.Id));
                    if (row.Id % 5 == 0) records.Delete(row.Id);
                }
                db.Commit().Should().BeTrue();
                seen.Add("stored");
                seen.AddRange(records.FindAll().Select(row => row.Describe()));
                return seen.ToArray();
            }

            var expected = Loop(direct: false);
            expected.Should().HaveCountGreaterThan(60);
            Loop(direct: true).Should().Equal(expected);
        }

        private static ReadRecord Changed(int id, int score)
        {
            var record = ReadRecord.Create(id);
            record.Score = score;
            record.Ratio = id / 3.0 + 30 * score; // every key is different: an index has no fixed order of equal ones
            record.Name = "changed " + new string('x', id % 2 == 0 ? 3000 : 3);
            record.Flag = true;
            return record;
        }

        [Theory]
        [InlineData(CompactStorageMode.Legacy, "Europe/Vienna")]
        [InlineData(CompactStorageMode.Compact, "Europe/Vienna")]
        [InlineData(CompactStorageMode.Legacy, "Australia/Lord_Howe")]
        [InlineData(CompactStorageMode.Compact, "Australia/Lord_Howe")]
        public void Dates_of_a_repeated_local_hour_keep_their_instant(CompactStorageMode mode, string zone)
        {
            using var local = new LocalZone(zone);
            // every half hour around both changes of the clock, in both hemispheres
            var instants = new[] { new DateTime(2026, 4, 4, 12, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 24, 20, 0, 0, DateTimeKind.Utc) }
                .SelectMany(start => Enumerable.Range(0, 48).Select(i => start.AddMinutes(30 * i))).ToArray();

            (string[] Read, long[] Written) Run(bool direct)
            {
                using var file = new TempFile();
                using var db = GeneratedRead_Tests.Open(mode, direct, file.Filename);
                var records = db.GetGeneratedCollection<ReadRecord>("records");
                records.Insert(instants.Select((instant, i) => new ReadRecord { Id = i + 1, When = instant, Any = instant }));
                var read = records.FindAll().Select(row => row.Describe())
                    .Concat(instants.Select(instant => string.Join(",", records.Query().Where("When = @0", instant).ToList().Select(row => row.Id))))
                    .Concat(instants.Select(instant => string.Join(",", records.Query().Where("Any <= @0", instant).ToList().Select(row => row.Id)))).ToArray();
                // what was read is written again and must still be the same instant
                foreach (var row in records.FindAll().ToList()) records.Update(row).Should().BeTrue();
                db.UtcDate = true;
                var written = db.GetCollection("records").FindAll().OrderBy(row => row["_id"].AsInt32)
                    .SelectMany(row => new[] { row["When"].AsDateTime.Ticks, row["Any"].AsDateTime.Ticks }).ToArray();
                return (read, written);
            }

            var documents = Run(direct: false);
            var entities = Run(direct: true);
            entities.Read.Should().Equal(documents.Read);
            entities.Written.Should().Equal(documents.Written);
            entities.Written.Should().Equal(instants.SelectMany(instant => new[] { instant.Ticks, instant.Ticks }));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Parameter_without_a_value_is_refused(bool direct)
        {
            using var file = new TempFile();
            using var db = GeneratedRead_Tests.Open(CompactStorageMode.Compact, direct, file.Filename);
            var records = db.GetGeneratedCollection<ReadRecord>("records");
            records.Insert(Enumerable.Range(1, 5).Select(ReadRecord.Create));

            foreach (var condition in new[] { "_id = @0", "Score > @0", "Name = 'x' OR Score = @missing" })
                records.Invoking(x => x.Find(condition).ToList()).Should().Throw<LiteException>(condition);
            records.Count("Score > @0", 2).Should().Be(3);
        }
    }
}
