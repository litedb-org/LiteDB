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

        // The first writable open of a file with the old order rebuilds its indexes. It compares their keys before it writes.
        [Theory]
        [InlineData("direct")]
        [InlineData("shared")]
        public void Refused_check_before_an_index_migration_keeps_every_document(string connection)
        {
            using var file = new TempFile();
            using (var db = Open(file, "direct"))
            {
                Fill(db);
                db.GetCollection("rows").EnsureIndex("value");
            }
            IndexMigrationFixtures.Rewrite(file.Filename, null, header => header[LiteDB.Engine.EnginePragmas.P_INDEX_ORDER_VERSION] = 0);

            NestedDocuments.RunWithoutStackToNest(() => Refuse(() =>
            {
                using var db = Open(file, connection);
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 5 });
            }));

            using (var db = Open(file, connection))
            {
                Rows(db).Should().Be(10);
                db.GetCollection("rows").Count(Query.EQ("value", Key(1))).Should().Be(4);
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
            // rows with equal keys come in an order that differs from run to run
            var last = rows.Find(Query.EQ("value", Key(1))).Last()["_id"];

            // a transaction belongs to its thread
            NestedDocuments.RunWithLowStack(() =>
            {
                db.BeginTrans();
                // the loop follows changes only on a snapshot that was opened for writing
                rows.Insert(new BsonDocument { ["_id"] = 11 });
                foreach (var _ in rows.Find(Query.EQ("value", Key(1))))
                {
                    rows.DropIndex("value");
                    var later = new BsonDocument { ["_id"] = last, ["value"] = Key(1), ["changed"] = true };
                    NestedDocuments.RefuseContainers(() => Refuse(() => rows.Update(later)));
                    break;
                }
                db.Rollback();
            });
            Rows(db).Should().Be(10);
        }

        // A write opens the engine under the lock of Shared mode.
        [Fact]
        public void Refused_automatic_rebuild_in_a_shared_write_keeps_every_document()
        {
            using var file = new TempFile();
            using (var db = Open(file, "direct")) Fill(db);
            IndexMigrationFixtures.Rewrite(file.Filename, null, header => header[LiteDB.Engine.HeaderPage.P_INVALID_DATAFILE_STATE] = 1);

            NestedDocuments.RunWithoutStackToNest(() => Refuse(() =>
            {
                using var db = Open(file, "shared", ";auto-rebuild=true");
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 5 });
            }));

            using (var db = Open(file, "shared", ";auto-rebuild=true")) Rows(db).Should().Be(10);
        }

        // The reader reports the error of a later row itself.
        [Theory]
        [InlineData("direct")]
        [InlineData("shared")]
        public void Refusal_at_a_later_row_unwinds_the_stack(string connection)
        {
            using var file = new TempFile();
            using var db = Open(file, connection);
            var rows = db.GetCollection("rows");
            rows.Insert(Enumerable.Range(1, 599).Select(i => new BsonDocument { ["_id"] = i, ["value"] = i < 599 ? new BsonValue(1) : Key(1), ["pad"] = new string('x', 900) }));
            var read = 0;
            Action loop = () => { foreach (var _ in rows.Find("$.value = 1 OR $.value = " + Nested)) read++; };
            loop();
            // with content in the log, the last reader looks for a checkpoint when it is disposed
            rows.Insert(new BsonDocument { ["_id"] = 600 });
            read = 0;

            NestedDocuments.RunWithoutStackToNest(() => Refuse(loop));

            read.Should().BeGreaterThan(0);
            Rows(db).Should().Be(600);
        }

        // Shared mode keeps a snapshot for the next reads.
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(3)]
        public void Refused_find_on_a_kept_snapshot_unwinds_the_stack(int readsBefore)
        {
            using var file = new TempFile();
            using var db = Open(file, "shared");
            Fill(db);
            for (var i = 0; i < 3; i++) Operations["find"](db);
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1000 });
            for (var i = 0; i < readsBefore; i++) Operations["find"](db);

            NestedDocuments.RunWithoutStackToNest(() => Refuse(() => Operations["find"](db)));

            Rows(db).Should().Be(11);
        }

        [Fact]
        public void Refused_find_in_a_shared_transaction_unwinds_the_stack()
        {
            using var file = new TempFile();
            using var db = Open(file, "shared");
            Fill(db);
            Operations["find"](db);

            // a transaction belongs to its thread
            NestedDocuments.RunWithLowStack(() =>
            {
                db.BeginTrans();
                NestedDocuments.RefuseContainers(() => Refuse(() => Operations["find"](db)));
                db.Rollback();
            });

            Rows(db).Should().Be(10);
        }

        // The value of a LINQ query is mapped while the query is translated, the second time by the cached translation.
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void Refused_value_of_a_linq_query_keeps_its_error(int queriesBefore)
        {
            using var db = new LiteDatabase(new MemoryStream());
            var rows = db.GetCollection<Row>("rows");
            rows.Insert(new Row { Id = 1, Value = new Inner { Number = 1 } });
            var value = new Inner { Number = 1 };
            for (var i = 0; i < queriesBefore; i++) rows.Find(x => x.Value == value).ToList().Should().HaveCount(1);

            NestedDocuments.RunWithoutStackToNest(() =>
                Assert.Throws<LiteException>(() => rows.Find(x => x.Value == value).ToList()).ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH));
        }

        // The error of a registered serializer, and how the translation reports it.
        [Theory]
        [InlineData(typeof(InvalidOperationException), typeof(InvalidOperationException))]
        [InlineData(typeof(FormatException), typeof(NotSupportedException))]
        public void Error_in_a_linq_value_reuses_the_stack_of_the_original_error(Type error, Type reported)
        {
            var mapper = new BsonMapper();
            mapper.RegisterType<Inner>(x => x.Number == 2 ? throw (Exception)Activator.CreateInstance(error) : new BsonValue(x.Number), _ => new Inner());
            using var db = new LiteDatabase(new MemoryStream(), mapper);
            var rows = db.GetCollection<Row>("rows");
            Action<int> find = number => { var value = new Inner { Number = number }; rows.Find(x => x.Value == value).ToList(); };

            NestedDocuments.RunWithStack(1024, () =>
            {
                Assert.Throws(reported, () => find(2));
                NestedDocuments.StackBelowFirstThrow(() => Assert.Throws(reported, () => find(2)), atLeast: 1).Should().BeLessThan(NestedDocuments.StackOfRethrows(1024));
                find(1); // now the translation is cached: the value fails there first, and then a little deeper in the translator
                NestedDocuments.StackBelowFirstThrow(() => Assert.Throws(reported, () => find(2))).Should().BeLessThan(NestedDocuments.StackOfRethrows(3000));
            });
        }

        [Fact]
        public void Refused_upload_unwinds_the_stack()
        {
            using var db = new LiteDatabase(new MemoryStream());
            var storage = db.GetStorage<BsonDocument>("files", "chunks");
            storage.Upload(Key(1), "a", new MemoryStream(new byte[10]));

            NestedDocuments.RunWithoutStackToNest(() => Refuse(() => storage.Upload(Key(2), "b", new MemoryStream(new byte[10]))));

            storage.FindAll().Should().HaveCount(1);
            storage.Upload(Key(2), "b", new MemoryStream(new byte[10]));
            storage.FindAll().Should().HaveCount(2);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Refused_file_record_unwinds_the_stack_and_keeps_the_stored_file(bool transaction)
        {
            using var db = new LiteDatabase(new MemoryStream());
            var storage = db.GetStorage<string>();
            storage.Upload("a", "a", new MemoryStream(new byte[10]));

            var metadata = new BsonDocument { ["tag"] = Key(1) };
            NestedDocuments.RunWithLowStack(() =>
            {
                if (transaction) db.BeginTrans();
                var stream = storage.OpenWrite("a", "a", metadata);
                stream.Write(new byte[20], 0, 20);
                // the cleanup runs a query, which is refused a little deeper
                NestedDocuments.RefuseContainers(() => Refuse(stream.Flush, within: 4096));
                stream.Dispose();
                if (transaction) db.Rollback();
            });

            storage.FindById("a").Length.Should().Be(10);
            storage.Upload("a", "a", new MemoryStream(new byte[30]));
            storage.FindById("a").Length.Should().Be(30);
        }

        // While a reader is open, a write keeps the mutex on a thread of its own and opens the engine there.
        [Fact]
        public void Refused_shared_open_beside_a_reader_unwinds_the_stack()
        {
            using var file = new TempFile();
            using (var db = Open(file, "direct")) db.GetCollection("rows").Insert(Enumerable.Range(1, 3000).Select(x => new BsonDocument { ["_id"] = x, ["pad"] = new string('x', 900) }));
            using var engine = new SharedEngine(new LiteDB.Engine.EngineSettings { Filename = file.Filename });
            var rows = new[] { new BsonDocument { ["_id"] = 5000 } };

            NestedDocuments.RunWithLowStack(() =>
            {
                using var reader = engine.Query("rows", new Query());
                reader.Read();
                engine.SimulateOpenEngine = () => { Key(1).GetHashCode(); return null; };
                NestedDocuments.RefuseContainers(() => Refuse(() => engine.Insert("rows", rows, BsonAutoId.Int32)));
                engine.SimulateOpenEngine = null;
            });

            engine.Insert("rows", rows, BsonAutoId.Int32).Should().Be(1);
        }

        public class Row { public int Id { get; set; } public Inner Value { get; set; } }

        public class Inner { public int Number { get; set; } }

        // The compact format is tried before BSON and recurses up to 64 levels.
        [Theory]
        [InlineData(0)]
        [InlineData(8)]
        [InlineData(16)]
        [InlineData(24)]
        [InlineData(32)]
        public void Document_is_stored_where_the_compact_format_runs_out_of_stack(int kilobytes)
        {
            using var db = new LiteDatabase(new MemoryStream());
            var rows = db.GetCollection("rows");
            // a repeated shape makes the compact format worth trying
            for (var i = 0; i < 20; i++) rows.Insert(NestedDocuments.Create(i, 60));

            NestedDocuments.RunAboveLowStack(kilobytes, () =>
            {
                rows.Insert(NestedDocuments.Create(100, 60));
                rows.Insert(NestedDocuments.Create(101, 100));
            });

            NestedDocuments.Depth(rows.FindById(100)).Should().Be(60);
            NestedDocuments.Depth(rows.FindById(101)).Should().Be(100);
        }

        // a sort of the runtime wraps the error of its comparer once
        private static void Refuse(Action operation, int wrapped = 0, int within = 1024) =>
            NestedDocuments.StackBelowFirstThrow(() => Assert.Throws<LiteException>(operation).ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH), wrapped)
                .Should().BeLessThan(NestedDocuments.StackOfRethrows(within));

        private static LiteDatabase Open(TempFile file, string connection, string options = "") =>
            new LiteDatabase("filename=" + file.Filename + ";connection=" + connection + options);

        private static BsonDocument Key(int id) => new BsonDocument { ["id"] = id };

        private static void Fill(LiteDatabase db) =>
            db.GetCollection("rows").Insert(Enumerable.Range(1, 10).Select(x => new BsonDocument { ["_id"] = Key(x), ["value"] = Key(x % 3) }));

        private static int Rows(LiteDatabase db) => db.GetCollection("rows").FindAll().Count();
    }
}
