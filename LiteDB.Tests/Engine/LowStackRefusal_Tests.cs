using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// The engine compares and hashes documents. Where the stack is too low for that, the operation fails with an ordinary
    /// error: nothing is lost, and the error does not need more stack for every method it passes (#2981).
    /// </summary>
    public class LowStackRefusal_Tests
    {
        private const string Nested = "{ key: { x: 1 } }";

        private static readonly Dictionary<string, Action<LiteDatabase>> Operations = new Dictionary<string, Action<LiteDatabase>>
        {
            ["insert"] = db => db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = Key(100) }),
            ["find"] = db => db.GetCollection("rows").Find("$.value = " + Nested).ToList(),
            ["count"] = db => db.GetCollection("rows").Count("$.value = " + Nested),
            ["order"] = db => db.GetCollection("rows").Query().OrderBy("$.value").ToList(),
            ["order with limit"] = db => db.GetCollection("rows").Query().OrderBy("$.value").Limit(3).ToList(),
            ["group"] = db => db.Execute("SELECT @key FROM rows GROUP BY $.value ORDER BY @key").ToList(),
            ["delete"] = db => db.GetCollection("rows").DeleteMany("$.value = " + Nested),
            ["index"] = db => db.GetCollection("rows").EnsureIndex("value"),
        };

        public static IEnumerable<object[]> Cases() =>
            from operation in Operations.Keys
            from connection in new[] { "direct", "shared" }
            select new object[] { operation, connection };

        [Theory]
        [MemberData(nameof(Cases))]
        public void Refused_operation_changes_nothing_and_unwinds_the_stack(string operation, string connection)
        {
            using var file = new TempFile();
            using var db = Open(file, connection);
            Fill(db);
            // everything is compiled before the stack is low
            Operations[operation](db);
            db.DropCollection("rows");
            Fill(db);

            NestedDocuments.RunWithoutStackToNest(() => Refuse(() => Operations[operation](db), operation.StartsWith("order") || operation == "group" ? 1 : 0));

            Rows(db).Should().Be(10);
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = Key(11) });
            Rows(db).Should().Be(11);
        }

        // The keys are hashed to find duplicates. A refusal was logged as a damaged document, which the new file lacked.
        [Theory]
        [InlineData("direct")]
        [InlineData("shared")]
        public void Refused_rebuild_keeps_every_document(string connection)
        {
            using var file = new TempFile();
            using (var db = Open(file, connection))
            {
                Fill(db);
                NestedDocuments.RunWithoutStackToNest(() => Refuse(() => db.Rebuild()));
            }

            using (var db = Open(file, connection))
            {
                Rows(db).Should().Be(10);
                db.Rebuild();
                Rows(db).Should().Be(10);
                db.CollectionExists("_rebuild_errors").Should().BeFalse();
            }
        }

        // The rebuild runs inside the open.
        [Theory]
        [InlineData("direct")]
        [InlineData("shared")]
        public void Refused_automatic_rebuild_keeps_every_document(string connection)
        {
            using var file = new TempFile();
            using (var db = Open(file, "direct")) Fill(db);
            IndexMigrationFixtures.Rewrite(file.Filename, null, header => header[LiteDB.Engine.HeaderPage.P_INVALID_DATAFILE_STATE] = 1);

            NestedDocuments.RunWithoutStackToNest(() => Refuse(() =>
            {
                using var db = Open(file, connection, ";auto-rebuild=true");
                Rows(db);
            }));

            using (var db = Open(file, connection, ";auto-rebuild=true"))
            {
                Rows(db).Should().Be(10);
                db.CollectionExists("_rebuild_errors").Should().BeFalse();
            }
        }

        // The conditions of the index are tested with the changed row. A refusal was taken for a row that left the index.
        [Fact]
        public void Refused_change_inside_a_loop_leaves_no_row_out()
        {
            using var db = new LiteDatabase(new MemoryStream());
            var rows = db.GetCollection("rows");
            rows.Insert(Enumerable.Range(1, 10).Select(x => new BsonDocument { ["_id"] = x, ["value"] = Key(1) }));
            rows.EnsureIndex("value");

            // a transaction belongs to its thread
            NestedDocuments.RunWithLowStack(() =>
            {
                db.BeginTrans();
                // the loop follows changes only on a snapshot that was opened for writing
                rows.Insert(new BsonDocument { ["_id"] = 11 });
                foreach (var _ in rows.Find(Query.EQ("value", Key(1))))
                {
                    rows.DropIndex("value");
                    var later = new BsonDocument { ["_id"] = 5, ["value"] = Key(1), ["changed"] = true };
                    NestedDocuments.RefuseContainers(() => Refuse(() => rows.Update(later)));
                    break;
                }
                db.Rollback();
            });
            Rows(db).Should().Be(10);
        }

        // a sort of the runtime wraps the error of its comparer once
        private static void Refuse(Action operation, int wrapped = 0) =>
            NestedDocuments.StackBelowFirstThrow(() => Assert.Throws<LiteException>(operation).ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH), wrapped)
                .Should().BeLessThan(1024);

        private static LiteDatabase Open(TempFile file, string connection, string options = "") =>
            new LiteDatabase("filename=" + file.Filename + ";connection=" + connection + options);

        private static BsonDocument Key(int id) => new BsonDocument { ["id"] = id };

        private static void Fill(LiteDatabase db) =>
            db.GetCollection("rows").Insert(Enumerable.Range(1, 10).Select(x => new BsonDocument { ["_id"] = Key(x), ["value"] = Key(x % 3) }));

        private static int Rows(LiteDatabase db) => db.GetCollection("rows").FindAll().Count();
    }
}
