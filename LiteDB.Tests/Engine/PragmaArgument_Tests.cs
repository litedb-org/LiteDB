using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>A pragma value that cannot be stored is a wrong argument: it is refused before anything is written.</summary>
    public class PragmaArgument_Tests
    {
        public static IEnumerable<object[]> Refused()
        {
            var wrong = new BsonValue[]
            {
                "abc", "", new BsonDocument(), new BsonArray(1), new byte[] { 1 }, ObjectId.NewObjectId(), Guid.NewGuid(),
                DateTime.UtcNow, double.NaN, double.PositiveInfinity, double.MaxValue, decimal.MaxValue, BsonValue.MinValue, BsonValue.MaxValue
            };
            foreach (var name in new[] { "USER_VERSION", "TIMEOUT", "LIMIT_SIZE", "CHECKPOINT" })
                foreach (var value in wrong) yield return new object[] { name, value };
            foreach (var value in wrong.Take(8)) yield return new object[] { "UTC_DATE", value };
            foreach (var name in new[] { "USER_VERSION", "TIMEOUT", "CHECKPOINT" }) yield return new object[] { name, long.MaxValue };
            // Accepted by a comparison of BSON values, but not once converted.
            yield return new object[] { "TIMEOUT", 0.4 };
            yield return new object[] { "TIMEOUT", "0" };
            yield return new object[] { "TIMEOUT", "-5" };
            yield return new object[] { "TIMEOUT", false };
            // More milliseconds than the locks can count.
            yield return new object[] { "TIMEOUT", int.MaxValue / 1000 + 1 };
            yield return new object[] { "TIMEOUT", int.MaxValue };
            yield return new object[] { "CHECKPOINT", "-5" };
            yield return new object[] { "LIMIT_SIZE", "1" };
            yield return new object[] { "LIMIT_SIZE", true };
            foreach (var name in new[] { "USER_VERSION", "TIMEOUT", "LIMIT_SIZE", "CHECKPOINT", "UTC_DATE" }) yield return new object[] { name, null };
        }

        [Fact]
        public void A_wrong_value_is_refused_and_changes_nothing()
        {
            using var file = new TempFile();
            var failures = new List<string>();
            foreach (var row in Refused())
            {
                var name = (string)row[0];
                var value = row[1] as BsonValue ?? (row[1] == null ? null : new BsonValue(row[1]));
                using var db = new LiteDatabase(file.Filename);
                var before = db.Pragma(name);
                try
                {
                    db.Pragma(name, value);
                    failures.Add($"{name}={value}: accepted as {db.Pragma(name)}");
                    continue;
                }
                catch (Exception ex) when (!(ex is LiteException lex && lex.ErrorCode == LiteException.ENGINE_DISPOSED)) { }
                catch (Exception ex) { failures.Add($"{name}={value}: {ex.Message}"); }
                try
                {
                    if (db.Pragma(name) != before) failures.Add($"{name}={value}: changed to {db.Pragma(name)}");
                    db.GetCollection("col").Insert(new BsonDocument());
                }
                catch (Exception ex) { failures.Add($"{name}={value}: stopped the engine ({ex.Message})"); }
            }
            failures.Should().BeEmpty();
        }

        [Theory]
        [InlineData("PRAGMA USER_VERSION = 'abc'")]
        [InlineData("PRAGMA UTC_DATE = 'abc'")]
        [InlineData("PRAGMA TIMEOUT = 'abc'")]
        [InlineData("PRAGMA CHECKPOINT = 'abc'")]
        [InlineData("PRAGMA LIMIT_SIZE = 'abc'")]
        public void A_wrong_value_in_sql_does_not_stop_the_database(string sql)
        {
            using var db = new LiteDatabase(":memory:");
            Action run = () => db.Execute(sql);
            run.Should().Throw<Exception>();
            db.GetCollection("col").Insert(new BsonDocument());
            db.GetCollection("col").Count().Should().Be(1);
        }

        [Theory]
        [InlineData("USER_VERSION", 7, 7)]
        [InlineData("USER_VERSION", -7, -7)]
        [InlineData("USER_VERSION", "12", 12)]
        [InlineData("USER_VERSION", 3.0, 3)]
        [InlineData("TIMEOUT", 5, 5)]
        [InlineData("TIMEOUT", "5", 5)]
        [InlineData("TIMEOUT", int.MaxValue / 1000, int.MaxValue / 1000)]
        [InlineData("LIMIT_SIZE", 1048576, 1048576L)]
        [InlineData("LIMIT_SIZE", "1048576", 1048576L)]
        [InlineData("CHECKPOINT", 0, 0)]
        [InlineData("CHECKPOINT", "20", 20)]
        [InlineData("UTC_DATE", true, true)]
        public void A_convertible_value_is_still_accepted_and_stored(string name, object value, object expected)
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename))
            {
                db.Pragma(name, new BsonValue(value));
                db.Pragma(name).RawValue.Should().Be(expected);
                db.GetCollection("col").Insert(new BsonDocument());
            }
            using var reopened = new LiteDatabase(file.Filename);
            reopened.Pragma(name).RawValue.Should().Be(expected);
        }

        [Fact]
        public void A_stored_timeout_that_the_locks_refuse_is_shortened()
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename)) db.GetCollection("col").Insert(new BsonDocument());
            var bytes = File.ReadAllBytes(file.Filename);
            var header = new BufferSlice(bytes, 0, Constants.PAGE_SIZE);
            header.Write(int.MaxValue, EnginePragmas.P_TIMEOUT);
            PageChecksum.Write(header);
            File.WriteAllBytes(file.Filename, bytes);

            using var reopened = new LiteDatabase(file.Filename);
            reopened.Pragma("TIMEOUT").AsInt32.Should().Be(int.MaxValue / 1000);
            reopened.GetCollection("col").Insert(new BsonDocument());
        }
    }
}
