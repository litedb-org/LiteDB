using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Vector;
using Xunit;
using static LiteDB.Tests.Regressions.VectorMetadataDamageFiles;

namespace LiteDB.Tests.Regressions
{
    // A legacy (unordered) file opened read-only with a legacy index scan never reaches the
    // migration that reports missing vector metadata, so its vector queries must check the
    // recorded damage themselves instead of falling back to a scalar cosine scan.
    public class VectorMetadataLegacyRead_Tests
    {
        public static IEnumerable<object[]> Cases()
        {
            foreach (var kind in new[] { "malformed", "incomplete", "duplicated", "slot", "dimension", "metric" })
            foreach (var password in new[] { null, "vector-secret" })
                yield return new object[] { kind, password };
        }

        [Theory]
        [MemberData(nameof(Cases))]
        public void Read_only_legacy_vector_query_refuses_damaged_metadata(string kind, string password)
        {
            using var file = new TempFile();
            LegacyFixture(file.Filename, password);
            var readOnly = Connection(file.Filename, password) + ";readonly=true;legacy index scan=true";
            using (var healthy = new LiteDatabase(readOnly))
            {
                var query = Nearest(healthy);
                query.GetPlan()["index"]["name"].AsString.Should().Be("embedding", "the healthy legacy index serves the query");
                query.ToArray().Should().HaveCount(3);
            }

            Damage(file.Filename, password, kind);
            var data = File.ReadAllBytes(file.Filename);
            var log = LogBytes(file.Filename);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using (var db = new LiteDatabase(readOnly))
                {
                    Action query = () => Nearest(db).ToArray();
                    var error = query.Should().Throw<LiteException>().Which;
                    error.ErrorCode.Should().Be(LiteException.INVALID_DATAFILE_STATE);
                    error.Message.Should().Contain("'docs'").And.Contain("'embedding'").And.Contain("Rebuild");
                    db.GetCollection("docs").Count().Should().Be(40, "documents stay inspectable");
                }
                File.ReadAllBytes(file.Filename).Should().Equal(data);
                LogBytes(file.Filename).Should().Equal(log);
            }
        }

        private static ILiteQueryableResult<BsonDocument> Nearest(LiteDatabase db) =>
            db.GetCollection("docs").Query().TopKNear("Embedding", new[] { 20f, 1f }, 3);
    }
}
