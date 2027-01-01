using System;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Tests.Engine.OrderedIndexFixtures;

namespace LiteDB.Tests.Issues
{
    public class Issue3270_Tests
    {
        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void Inserts_that_match_current_computed_keys_are_refused_while_unique_index_keys_are_outdated(ConnectionType connection)
        {
            using var file = Create(null, engine => AddStaleRows(engine, "rows", unique: true));
            var settings = new ConnectionString { Filename = file.Filename, Connection = connection };

            using (var db = new LiteDatabase(settings))
            {
                Pending(db).Should().BeTrue();
                var rows = db.GetCollection("rows");
                Ids(rows, 1).Should().Equal(new[] { 1, 3 });

                // Stale index still holds row 1 under the old key 2; a new row with the current key 1 would
                // not see row 1 when AddNode checks uniqueness against outdated entries.
                Action insert = () => rows.Insert(Row(7, new BsonArray(), new BsonArray { BsonValue.Null }));
                insert.Should().Throw<LiteException>()
                    .WithMessage("*outdated keys*");

                db.GetCollection("other").Count().Should().Be(0);
                db.GetCollection("other").Insert(new BsonDocument { ["v"] = 1 });
                db.GetCollection("other").Count().Should().Be(1);
            }
        }
    }
}