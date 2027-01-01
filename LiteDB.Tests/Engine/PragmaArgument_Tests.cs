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
            yield return new object[] { "LIMIT_SIZE", "30000" };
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

        [Theory]
        [InlineData(EnginePragmas.P_TIMEOUT, int.MaxValue, "TIMEOUT", int.MaxValue / 1000)]
        [InlineData(EnginePragmas.P_TIMEOUT, 0, "TIMEOUT", 1)]
        [InlineData(EnginePragmas.P_TIMEOUT, -5, "TIMEOUT", 1)]
        [InlineData(EnginePragmas.P_CHECKPOINT, -5, "CHECKPOINT", 0)]
        [InlineData(EnginePragmas.P_LIMIT_SIZE, 1, "LIMIT_SIZE", 32768)]
        [InlineData(EnginePragmas.P_LIMIT_SIZE, 0, "LIMIT_SIZE", long.MaxValue)]
        public void A_refused_value_that_an_earlier_version_stored_is_read_as_the_nearest_valid_one(int position, int stored, string name, long expected)
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename)) db.GetCollection("col").Insert(new BsonDocument());
            var bytes = File.ReadAllBytes(file.Filename);
            var header = new BufferSlice(bytes, 0, Constants.PAGE_SIZE);
            if (name == "LIMIT_SIZE") header.Write((long)stored, position);
            else header.Write(stored, position);
            PageChecksum.Write(header);
            File.WriteAllBytes(file.Filename, bytes);

            using (var db = new LiteDatabase(file.Filename))
            {
                db.Pragma(name).AsInt64.Should().Be(expected);
                if (name != "LIMIT_SIZE") db.GetCollection("col").Insert(new BsonDocument());
                db.Rebuild();
                db.Pragma(name).AsInt64.Should().Be(expected);
                db.GetCollection("col").Count().Should().Be(name == "LIMIT_SIZE" ? 1 : 2);
            }
        }

        [Theory]
        [InlineData(262143)]
        [InlineData(262144)]
        [InlineData(int.MaxValue)]
        public void A_large_checkpoint_size_keeps_the_log(int pages)
        {
            using var log = new MemoryStream();
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = log });
            engine.Pragma("CHECKPOINT", pages);
            for (var i = 0; i < 5; i++) engine.Insert("col", new[] { new BsonDocument() }, BsonAutoId.Int32);
            log.Length.Should().BeGreaterThan(5 * Constants.PAGE_SIZE);
        }

        [Theory]
        [InlineData(32768)]
        [InlineData(819200)]
        public void A_full_database_can_be_rebuilt(int limit)
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            db.Pragma("LIMIT_SIZE", limit);
            var col = db.GetCollection("col");
            Action fill = () =>
            {
                while (true) col.Insert(new BsonDocument { ["pad"] = new byte[3000] });
            };
            fill.Should().Throw<LiteException>();
            var count = col.Count();
            db.Rebuild();
            col.Count().Should().Be(count);
            db.Pragma("LIMIT_SIZE").AsInt64.Should().BeInRange(limit, limit + 8192);
        }
    }
}
