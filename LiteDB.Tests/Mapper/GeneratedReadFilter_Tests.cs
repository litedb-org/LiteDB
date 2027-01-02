using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.QueryTest;
using Xunit;

namespace LiteDB.Tests.Mapper
{
    /// <summary>
    /// A filtered query on a generated collection reads a row before the filter judges it once most rows match. The
    /// same query with ForUpdate always reads twice, first the fields of the filter and then the row, so it says what
    /// the results must be.
    /// </summary>
    public partial class GeneratedReadFilter_Tests
    {
        private const int Probe = FullDocumentScanStrategy.ProbeLength;

        internal static LiteDatabase Open(CompactStorageMode mode, string filename = ":memory:", string collation = "en-US/IgnoreCase", bool direct = true) =>
            new LiteDatabase(new ConnectionString { Filename = filename, CompactStorage = mode, Collation = new Collation(collation) }, ReadRecord.Mapper(direct));

        /// <summary>Every entity and every failure, in order, and how often the filter read the stored bytes.</summary>
        private static List<string> Outcomes(LiteDatabase db, BsonExpression filter, bool twice, out long filterReads)
        {
            var query = db.GetGeneratedCollection<ReadRecord>("records").Query().Where(filter);
            if (twice) query.ForUpdate();
            var outcomes = new List<string>();
            BorrowedQueryDiagnostics.Reset();
            using (var rows = query.ToEnumerable().GetEnumerator())
            {
                while (true)
                {
                    try
                    {
                        if (!rows.MoveNext()) break;
                        outcomes.Add(rows.Current.Describe());
                    }
                    catch (Exception ex) { outcomes.Add(ex.GetType().Name + "/" + (ex as LiteException)?.ErrorCode + "/" + ex.Message); }
                }
            }
            filterReads = BorrowedQueryDiagnostics.BorrowedPredicateExecutions;
            return outcomes;
        }

        private static void Insert(LiteDatabase db, int rows, Action<int, BsonDocument> change = null) =>
            db.GetCollection("records").Insert(Enumerable.Range(1, rows).Select(id =>
            {
                var document = ReadRecord.Serialize(ReadRecord.Create(id), default);
                change?.Invoke(id, document);
                return document;
            }));

        private static void Patch(string filename, string stored, string replacement) =>
            DamagedFilterField_Tests.Patch(filename, Encoding.ASCII.GetBytes(stored), Encoding.GetEncoding("ISO-8859-1").GetBytes(replacement));

        [Theory]
        [InlineData(CompactStorageMode.Legacy, "Score >= 0", Probe)]
        [InlineData(CompactStorageMode.Compact, "Score >= 0", Probe)]
        [InlineData(CompactStorageMode.Legacy, "score >= 0 AND (Name != 'x' OR Flag = true) AND Missing = null", 90)] // a field the entity does not have
        [InlineData(CompactStorageMode.Legacy, "Any.Inner > 0", 90)]
        [InlineData(CompactStorageMode.Legacy, "score >= 0 AND (Name != 'x' OR Flag = true)", Probe)]
        [InlineData(CompactStorageMode.Legacy, "Optional != 3", 90)] // rejected before the switch
        [InlineData(CompactStorageMode.Legacy, "Optional != 60", Probe)]
        [InlineData(CompactStorageMode.Legacy, "Amount < 50", 75)] // reads rows 33 to 47 once: 7 that match and the 8 misses that switch back
        public void Filter_reads_the_stored_bytes_only_until_most_rows_match(CompactStorageMode mode, string filter, int filterReads)
        {
            using var db = Open(mode);
            Insert(db, 90);
            var expected = Outcomes(db, filter, true, out var all);
            all.Should().Be(90);
            Outcomes(db, filter, false, out var some).Should().Equal(expected);
            some.Should().Be(filterReads);
            BorrowedQueryDiagnostics.DocumentsMaterialized.Should().Be(0);
        }

        [Fact]
        public void Filter_on_a_nested_entity_keeps_reading_the_stored_bytes()
        {
            using var engine = NestedOrder.Open(CompactStorageMode.Compact, 90, 1);
            using var db = NestedOrder.Connect(engine, true);
            var orders = db.GetGeneratedCollection<NestedOrder>("orders");
            BorrowedQueryDiagnostics.Reset();
            orders.Find("Home != null").Should().HaveCount(90);
            BorrowedQueryDiagnostics.BorrowedPredicateExecutions.Should().Be(90);
            BorrowedQueryDiagnostics.Reset();
            orders.Find("Numbers != null").Should().HaveCount(90);
            BorrowedQueryDiagnostics.BorrowedPredicateExecutions.Should().Be(Probe);
        }

        [Fact]
        public void Value_the_filter_cannot_judge_is_judged_by_the_document()
        {
            using var db = Open(CompactStorageMode.Legacy);
            Insert(db, 90);
            var filter = BsonExpression.Create("Blob <= @0", new BsonValue(new byte[] { 50, 0, 255 }));
            var expected = Outcomes(db, filter, true, out _);
            expected.Should().HaveCount(50);
            Outcomes(db, filter, false, out var filterReads).Should().Equal(expected);
            filterReads.Should().Be(Probe, "going back to the stored bytes would not avoid a document");
            BorrowedQueryDiagnostics.BorrowedPredicateFallbacks.Should().Be(90);
            BorrowedQueryDiagnostics.DocumentsMaterialized.Should().Be(90);
        }

        [Fact]
        public void Every_scalar_type_is_judged_without_a_document()
        {
            using var db = Open(CompactStorageMode.Legacy);
            Insert(db, 90);
            var row = ReadRecord.Serialize(ReadRecord.Create(45), default);
            foreach (var field in new[] { "Optional", "Name", "Score", "Ratio", "Amount", "Flag", "When", "Key" })
            {
                var filter = BsonExpression.Create($"{field} = @0 OR {field} != @0", row[field]);
                Outcomes(db, filter, false, out var filterReads).Should().HaveCount(90);
                filterReads.Should().Be(Probe, field);
                BorrowedQueryDiagnostics.DocumentsMaterialized.Should().Be(0, field);
            }
        }

        // The entity gets the last value, so that one decides. Before the switch the filter leaves it to the document.
        [Theory]
        [InlineData(5, 0L, 7L, true)]
        [InlineData(60, 0L, 7L, true)]
        [InlineData(60, 7L, 0L, false)]
        public void Repeated_field_is_judged_by_its_last_value_before_and_after_the_switch(int row, long first, long last, bool returned)
        {
            using var file = new TempFile();
            using (var db = Open(CompactStorageMode.Legacy, file.Filename))
            {
                Insert(db, 90, (id, document) =>
                {
                    document["Score"] = id == row ? first : 9L;
                    if (id == row) document["Scor#"] = last;
                });
                db.Checkpoint();
            }
            Patch(file.Filename, "Scor#", "Score");

            using var stored = Open(CompactStorageMode.Legacy, file.Filename);
            var expected = Outcomes(stored, "Score > 0", true, out _);
            var actual = Outcomes(stored, "Score > 0", false, out var filterReads);
            actual.Should().Equal(expected).And.HaveCount(returned ? 90 : 89);
            filterReads.Should().Be(Probe);
            BorrowedQueryDiagnostics.DocumentsMaterialized.Should().Be(row > Probe ? 0 : 1);
            if (returned) actual[row - 1].Should().StartWith($"{row}|name {row % 7}|{last}|");
        }

        // The filter does not read the damaged text. In BSON it passes over a damaged row it rejects; in compact storage
        // it finds the damage in every row.
        [Theory]
        [InlineData(CompactStorageMode.Legacy, "Codes", true, true)]
        [InlineData(CompactStorageMode.Legacy, "Codes", false, false)]
        [InlineData(CompactStorageMode.Legacy, "Unmapped", true, true)]
        [InlineData(CompactStorageMode.Legacy, "Unmapped", false, false)]
        [InlineData(CompactStorageMode.Compact, "Codes", true, true)]
        [InlineData(CompactStorageMode.Compact, "Codes", false, true)]
        [InlineData(CompactStorageMode.Compact, "Unmapped", true, true)]
        [InlineData(CompactStorageMode.Compact, "Unmapped", false, true)]
        public void Damaged_row_is_reported_or_passed_over_like_before_the_switch(CompactStorageMode mode, string field, bool matches, bool reported)
        {
            using var file = new TempFile();
            using (var db = Open(mode, file.Filename))
            {
                Insert(db, 90, (id, document) =>
                {
                    document["Unmapped"] = "text";
                    if (id != 60) return;
                    document[field] = field == "Codes" ? new BsonArray { "TextToDamage" } : new BsonValue("TextToDamage");
                    if (!matches) document["Score"] = -1L;
                });
                GeneratedRead_Tests.CompactStorage(db).Should().Be(mode == CompactStorageMode.Compact);
                db.Checkpoint();
            }
            Patch(file.Filename, "TextToDamage", "Text\u00ffoDamage");

            List<string> expected;
            // Damage in a BSON document stops the engine, so each way of reading opens the file again.
            using (var stored = Open(mode, file.Filename)) expected = Outcomes(stored, "Score >= 0", true, out _);
            using (var stored = Open(mode, file.Filename))
            {
                Outcomes(stored, "Score >= 0", false, out var filterReads).Should().Equal(expected);
                filterReads.Should().Be(Probe + 1);
            }
            expected.Should().HaveCount(reported ? 60 : 89);
            expected.Count(outcome => outcome.IndexOf("Exception/", StringComparison.Ordinal) >= 0).Should().Be(reported ? 1 : 0);
        }

        // The decoder calls the type zero unknown, and the filter calls it a terminator that comes too early.
        [Fact]
        public void Damaged_type_gives_the_error_from_before_the_switch()
        {
            using var file = new TempFile();
            using (var db = Open(CompactStorageMode.Legacy, file.Filename))
            {
                Insert(db, 90, (id, document) => { if (id == 60) document["Unmapped"] = new BsonDocument { ["damaged"] = "text" }; });
                db.Checkpoint();
            }
            Patch(file.Filename, "\u0002damaged\0", "\0damaged\0");

            List<string> Read(bool twice)
            {
                using var stored = Open(CompactStorageMode.Legacy, file.Filename); // this error stops the engine
                return Outcomes(stored, "Score >= 0", twice, out _);
            }
            var expected = Read(twice: true);
            expected.Should().HaveCount(60).And.Subject.Last().Should().StartWith("LiteException/999/");
            Read(twice: false).Should().Equal(expected);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Setter_can_move_the_filtered_query_that_is_creating_the_entity(bool direct)
        {
            using var db = Open(CompactStorageMode.Compact, direct: direct);
            Insert(db, 60);
            var records = db.GetGeneratedCollection<ReadRecord>("records");
            var expected = records.FindAll().Select(r => r.Describe()).ToArray();
            using var rows = records.Find("Score >= 0").GetEnumerator();
            string inner = null;
            ReadRecord.OnSet = (entity, property) =>
            {
                if (entity.Id != 40 || property != nameof(ReadRecord.Name)) return;
                rows.MoveNext().Should().BeTrue();
                inner = rows.Current.Describe();
            };
            try
            {
                for (var i = 0; i < 40; i++) rows.MoveNext().Should().BeTrue();
            }
            finally { ReadRecord.OnSet = null; }

            rows.Current.Describe().Should().Be(expected[39], "the rest of row 40 must not come from row 41");
            inner.Should().Be(expected[40]);
            rows.MoveNext().Should().BeTrue();
            rows.Current.Describe().Should().Be(expected[41]);
        }

        // Row 60 differs from the parameter in its case only.
        [Theory]
        [InlineData("en-US/IgnoreCase", 89)]
        [InlineData("en-US/None", 90)]
        public void Collation_of_the_database_decides_after_the_switch(string collation, int rows)
        {
            using var db = Open(CompactStorageMode.Legacy, collation: collation);
            Insert(db, 90, (id, document) => { if (id == 60) document["Name"] = "ONLY"; });
            Outcomes(db, BsonExpression.Create("Name != @0", "only"), false, out var filterReads).Should().HaveCount(rows);
            filterReads.Should().Be(Probe);
        }
    }
}
