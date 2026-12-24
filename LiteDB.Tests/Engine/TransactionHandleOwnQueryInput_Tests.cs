using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Tests.Engine.TransactionHandleCooperativeWait_Tests;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A lazy query of a handle as the input of the same handle's write, and what stays refused inside a call.
    /// </summary>
    public class TransactionHandleOwnQueryInput_Tests
    {
        private static LiteDatabase Open(TempFile file, string mode) => new LiteDatabase($"Filename={file.Filename};Connection={mode}");

        public class Item { public int Id { get; set; } public string Name { get; set; } }

        [Theory]
        [InlineData("Direct", "insert")]
        [InlineData("Direct", "bulk")]
        [InlineData("Direct", "upsert")]
        [InlineData("Direct", "reader")]
        [InlineData("Shared", "insert")]
        [InlineData("Shared", "bulk")]
        [InlineData("Shared", "upsert")]
        [InlineData("Shared", "reader")]
        public void Lazy_query_of_the_handle_is_a_valid_input_of_its_write(string mode, string write)
        {
            using var file = new TempFile();
            using (var db = Open(file, mode))
            {
                db.GetCollection<Item>("a").Insert(Enumerable.Range(1, 50).Select(x => new Item { Id = x, Name = "n" + x }));
                using var tx = db.BeginTransaction();
                var target = tx.GetCollection<Item>("b");
                target.EnsureIndex(x => x.Name);
                target.Insert(new Item { Id = 100, Name = "own" });
                var source = tx.GetCollection<Item>("a").Find(x => x.Id > 10).Where(x => x.Id <= 20);
                switch (write)
                {
                    case "insert": Assert.Equal(10, target.Insert(source)); break;
                    case "bulk": Assert.Equal(10, target.InsertBulk(source, 3)); break;
                    case "upsert": Assert.Equal(10, target.Upsert(source)); break;
                    default:
                        using (var reader = tx.GetCollection("a").Query().Where("_id > 10 AND _id <= 20").ExecuteReader())
                            Assert.Equal(10, tx.GetCollection("b").Insert(Read(reader)));
                        break;
                }
                tx.Commit();
            }
            using var reopened = Open(file, "Direct");
            Assert.Equal(11, reopened.GetCollection("b").Count());
            Assert.Equal(15, reopened.GetCollection<Item>("b").FindOne(x => x.Name == "n15").Id);
        }

        private static IEnumerable<BsonDocument> Read(IBsonDataReader reader)
        {
            while (reader.Read()) yield return reader.Current.AsDocument;
        }

        // The query reads the collection that the statement writes: the same result as in an ordinary transaction.
        [Theory]
        [InlineData("update")]
        [InlineData("insert")]
        public void Query_over_the_written_collection_gives_what_an_ordinary_transaction_gives(string write)
        {
            string Result(bool handle)
            {
                using var file = new TempFile();
                using var db = Open(file, "Direct");
                db.GetCollection("a").EnsureIndex("v");
                db.GetCollection("a").Insert(Enumerable.Range(1, 300).Select(x => new BsonDocument { ["_id"] = x, ["v"] = x, ["p"] = new string('x', 200) }));
                using var tx = handle ? db.BeginTransaction() : null;
                if (!handle) db.BeginTrans();
                var rows = tx?.GetCollection("a") ?? db.GetCollection("a");
                // Bounded: a query by growing id would find the new documents and never end.
                if (write == "update") rows.Update(rows.FindAll().Select(x => { x["v"] = -x["v"].AsInt32; return x; }));
                else rows.Insert(rows.FindAll().Take(1000).Select(x => { x["_id"] = x["_id"].AsInt32 + 1000; x["v"] = x["v"].AsInt32 + 1000; return x; }));
                if (handle) tx.Commit(); else db.Commit();
                var all = db.GetCollection("a").FindAll().ToArray();
                Assert.Equal(all.Length, db.GetCollection("a").Query().OrderBy("v").ToDocuments().Count());
                foreach (var row in all) Assert.NotNull(db.GetCollection("a").FindOne(Query.EQ("v", row["v"])));
                return string.Join(";", all.Select(x => x["_id"].AsInt32 + ":" + x["v"].AsInt32));
            }
            Assert.Equal(Result(handle: false), Result(handle: true));
        }

        [Fact]
        public void Statement_whose_input_stays_open_in_the_handle_does_not_hold_up_the_commit()
        {
            using var file = new TempFile();
            using var db = Open(file, "Direct");
            db.GetCollection("a").Insert(Enumerable.Range(1, 5).Select(Row));
            using var tx = db.BeginTransaction();
            // Take(2) ends the enumeration, and disposes the query, before its end.
            Assert.Equal(2, tx.GetCollection("b").Insert(tx.GetCollection("a").FindAll().Take(2)));
            tx.Commit();
            Assert.Equal(2, db.GetCollection("b").Count());
        }

        [Fact]
        public void Another_thread_cannot_read_on_while_the_handle_executes_a_call()
        {
            using var file = new TempFile();
            using var db = Open(file, "Direct");
            db.GetCollection("a").Insert(Enumerable.Range(1, 5).Select(Row));
            using var tx = db.BeginTransaction();
            using var query = tx.GetCollection("a").FindAll().GetEnumerator();
            Assert.True(query.MoveNext());
            Exception overlap = null;
            IEnumerable<BsonDocument> Source()
            {
                // Not a task: waiting for one that has not started may run it on this thread.
                var other = new Thread(() => overlap = Record.Exception(() => query.MoveNext()));
                other.Start();
                other.Join();
                Assert.True(query.MoveNext());
                yield return query.Current;
            }
            Assert.Equal(1, tx.GetCollection("b").Insert(Source()));
            Assert.Contains("Overlapping", Assert.IsType<InvalidOperationException>(overlap).Message);
            Assert.Contains("ToList()", overlap.Message);
        }

        [Theory]
        [InlineData("write")]
        [InlineData("commit")]
        [InlineData("dispose")]
        [InlineData("into")]
        [InlineData("for-update")]
        [InlineData("system")]
        public void Other_use_of_the_handle_inside_its_call_is_refused_and_ends_it(string use)
        {
            using var file = new TempFile();
            using var db = Open(file, "Direct");
            db.GetCollection("a").Insert(Enumerable.Range(1, 5).Select(Row));
            using var tx = db.BeginTransaction();
            var rows = tx.GetCollection("a");
            var into = rows.Find(new Query { Into = "c" });
            var update = rows.Query().ForUpdate().ToEnumerable();
            var system = tx.GetCollection("$dump").FindAll();
            IEnumerable<BsonDocument> Source()
            {
                yield return Row(1);
                switch (use)
                {
                    case "write": rows.Insert(Row(10)); break;
                    case "commit": tx.Commit(); break;
                    case "dispose": tx.Dispose(); break;
                    case "into": into.ToList(); break;
                    case "for-update": update.ToList(); break;
                    case "system": system.ToList(); break;
                }
                yield return Row(2);
            }
            var error = Record.Exception(() => tx.GetCollection("b").Insert(Source()));
            Assert.True(error is InvalidOperationException || error is NotSupportedException, error?.ToString());
            // Half of the statement must not become part of a commit.
            Assert.Equal(LiteTransactionState.Failed, tx.State);
            Assert.Equal(0, db.GetCollection("b").Count());
            Assert.False(db.CollectionExists("c"));
        }

        // The engine batch ends between two calls of the engine, so only the handle can see the failure.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Failed_nested_query_ends_the_handle_also_when_the_input_swallows_it(bool swallow)
        {
            using var file = new TempFile();
            using var db = Open(file, "Direct");
            db.GetCollection("a").Insert(Row(1));
            using var tx = db.BeginTransaction();
            var system = tx.GetCollection("$dump").FindAll();
            IEnumerable<BsonDocument> Source()
            {
                for (var i = 1; i <= 4; i++) yield return Row(i);
                try { system.ToList(); }
                catch (Exception) when (swallow) { }
                yield return Row(5);
            }
            Assert.NotNull(Record.Exception(() => tx.GetCollection("b").InsertBulk(Source(), 2)));
            Assert.Equal(LiteTransactionState.Failed, tx.State);
            Assert.Equal(0, db.GetCollection("b").Count());
        }

        // A ReadTransform runs in the middle of an engine operation.
        [Fact]
        public void Query_of_the_handle_inside_an_engine_callback_is_refused()
        {
            using var file = new TempFile();
            Func<bool> step = null;
            Exception refused = null;
            var settings = new EngineSettings
            {
                Filename = file.Filename,
                ReadTransform = (_, value) =>
                {
                    var next = step;
                    step = null;
                    if (next != null) refused = Record.Exception(() => next());
                    return value;
                }
            };
            using var engine = new LiteEngine(settings);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("a").Insert(Enumerable.Range(1, 5).Select(Row));
            using var tx = db.BeginTransaction();
            using var query = tx.GetCollection("a").FindAll().GetEnumerator();
            Assert.True(query.MoveNext());
            step = query.MoveNext;
            Assert.NotNull(tx.GetCollection("a").FindById(3));
            Assert.Contains("Overlapping", Assert.IsType<InvalidOperationException>(refused).Message);
            Assert.True(query.MoveNext());
        }
    }
}
