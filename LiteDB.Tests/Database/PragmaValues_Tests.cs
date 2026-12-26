using System;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Database
{
    /// <summary>
    /// A pragma value the pragma cannot take is a user error: it is refused before the transaction, and the
    /// database stays open. A value of the wrong type passed the check, failed while the transaction committed,
    /// and closed the engine for every user of the file; LiteDB 5.0.21 threw the same exception and went on.
    /// </summary>
    [Trait("Category", "RegressionSince5021")]
    public class PragmaValues_Tests
    {
        private static readonly BsonValue[] _values =
        {
            "60s", "v2", "60", "-5", "", "true", true, false, 0, 1, -1, 0.4, 1e300, double.NaN, double.PositiveInfinity,
            1L << 40, int.MaxValue, int.MinValue, long.MinValue, 32767, 32768.4, 5m, new DateTime(2020, 1, 1), Guid.Empty,
            ObjectId.Empty, new byte[] { 1 }, new BsonArray { 1 }, new BsonDocument { ["a"] = 1 },
            BsonValue.Null, BsonValue.MinValue, BsonValue.MaxValue
        };

        public static IEnumerable<object[]> Names()
        {
            foreach (var name in new[] { Pragmas.USER_VERSION, Pragmas.COLLATION, Pragmas.TIMEOUT, Pragmas.LIMIT_SIZE, Pragmas.UTC_DATE, Pragmas.CHECKPOINT })
                yield return new object[] { name };
        }

        [Theory]
        [MemberData(nameof(Names))]
        public void Any_value_is_taken_or_refused_and_the_database_stays_open(string name)
        {
            foreach (var value in _values)
            {
                using var data = new MemoryStream();
                using var db = new LiteDatabase(data);
                var rows = db.GetCollection("rows");
                rows.Insert(new BsonDocument { ["_id"] = 1 });
                var before = db.Pragma(name);

                var error = Record.Exception(() => db.Pragma(name, value));

                var because = $"{name} = {value.Type} {value}: {error?.Message}";
                FluentActions.Invoking(() => rows.Insert(new BsonDocument { ["_id"] = 2 })).Should().NotThrow(because);
                if (error != null) db.Pragma(name).Should().Be(before, because);
                var after = db.Pragma(name);
                db.Checkpoint();
                using var reopened = new LiteDatabase(new MemoryStream(data.ToArray()));
                reopened.Pragma(name).Should().Be(after, because);
                reopened.GetCollection("rows").Count().Should().Be(2, because);
            }
        }

        [Theory]
        [InlineData("PRAGMA UTC_DATE = 1")]
        [InlineData("PRAGMA UTC_DATE = 'yes'")]
        [InlineData("PRAGMA TIMEOUT = '60s'")]
        [InlineData("PRAGMA USER_VERSION = 'v2'")]
        [InlineData("PRAGMA USER_VERSION = 1099511627776")]
        [InlineData("PRAGMA CHECKPOINT = 'often'")]
        [InlineData("PRAGMA LIMIT_SIZE = '1GB'")]
        public void A_refused_statement_leaves_the_file_usable_for_everyone(string sql)
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            using var other = new LiteDatabase(file.Filename); // the engine of a file serves the whole process
            FluentActions.Invoking(() => db.Execute(sql)).Should().Throw<Exception>();
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            other.GetCollection("rows").Count().Should().Be(1);
        }
    }
}
