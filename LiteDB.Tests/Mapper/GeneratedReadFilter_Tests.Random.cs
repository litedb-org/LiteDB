using System;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Mapper
{
    public partial class GeneratedReadFilter_Tests
    {
        [Theory]
        [InlineData(CompactStorageMode.Legacy, "en-US/IgnoreCase")]
        [InlineData(CompactStorageMode.Legacy, "en-US/None")]
        [InlineData(CompactStorageMode.Compact, "en-US/IgnoreCase")]
        [InlineData(CompactStorageMode.Compact, "tr-TR/IgnoreCase, IgnoreNonSpace")]
        public void Random_documents_and_filters_give_the_same_rows_either_way(CompactStorageMode mode, string collation)
        {
            const int rows = 120;
            var values = GeneratedRead_Tests.StoredValues().Concat(new BsonValue[] { "NAME 1", "name 1", "I", "ı", "naïve", "naive" }).ToArray();
            var fields = ReadRecord.Fields.Skip(1).ToArray();
            int switched = 0, judged = 0, failed = 0, different = 0;

            for (var seed = 0; seed < 15; seed++)
            {
                var random = new Random(seed);
                BsonValue Value() => values[random.Next(values.Length)];
                using var file = new TempFile();
                using (var db = Open(mode, file.Filename, collation))
                {
                    var changes = random.Next(1, 4) * 0.03;
                    Insert(db, rows, (id, document) =>
                    {
                        // The rows that the switch looks at first are more alike than the ones it then has to judge.
                        if (id <= Probe && random.Next(4) > 0) return;
                        foreach (var field in fields)
                        {
                            if (random.NextDouble() < changes) document[field] = Value();
                            if (random.NextDouble() < 0.05) document.Remove(field);
                            if (random.NextDouble() < 0.05) document[field] = BsonValue.Null;
                        }
                        if (random.Next(4) == 0) document["Unmapped"] = Value();
                        // Renamed below, so that the document has the field twice. Compact storage refuses that.
                        if (mode == CompactStorageMode.Legacy && random.Next(10) == 0) document[random.Next(2) == 0 ? "Scor#" : "Nam#"] = random.Next(2) == 0 ? Value() : BsonValue.Null;
                    });
                    db.GetCollection("records").Insert(new BsonDocument { ["_id"] = rows + 1, ["Scor#"] = 1, ["Nam#"] = "x" });
                    db.Checkpoint();
                }
                if (mode == CompactStorageMode.Legacy)
                {
                    Patch(file.Filename, "Scor#", "Score");
                    Patch(file.Filename, "Nam#", "Name");
                }

                using var stored = Open(mode, file.Filename, collation);
                for (var i = 0; i < 40; i++)
                {
                    var parameters = new BsonDocument();
                    string Condition()
                    {
                        var field = random.Next(12) == 0 ? "Unmapped" : random.Next(20) == 0 ? "Any.Inner" : fields[random.Next(fields.Length)];
                        var name = "p" + parameters.Count;
                        parameters[name] = random.Next(4) == 0 ? Value() : ReadRecord.Serialize(ReadRecord.Create(random.Next(Probe, rows)), default)[field];
                        // Mostly filters that many rows match, as those are the ones that switch.
                        var operation = random.Next(3) > 0 ? "!=" : new[] { ">=", "<=", ">", "<", "=" }[random.Next(5)];
                        return random.Next(5) == 0 ? $"@{name} {operation} {field}" : $"{field} {operation} @{name}";
                    }
                    var text = Condition();
                    for (var more = random.Next(3); more > 0; more--) text = random.Next(3) > 0 ? $"{text} AND {Condition()}" : $"({text} OR {Condition()})";
                    var filter = BsonExpression.Create(text, parameters);

                    var expected = Outcomes(stored, filter, true, out var all);
                    var actual = Outcomes(stored, filter, false, out var some);
                    actual.Should().Equal(expected, "seed {0}: {1} with {2}", seed, text, parameters);
                    all.Should().Be(rows + 1);
                    if (some < all) switched++;
                    if (some < all && expected.Count < all) different++;
                    judged += expected.Count;
                    failed += expected.Count(outcome => outcome.IndexOf("Exception/", StringComparison.Ordinal) >= 0);
                }
            }

            switched.Should().BeGreaterThan(150, "the comparison means nothing when both ways are the same one");
            different.Should().BeGreaterThan(70, "rows must also be rejected after the switch");
            failed.Should().BeGreaterThan(100);
            (judged - failed).Should().BeGreaterThan(10_000);
        }
    }
}
