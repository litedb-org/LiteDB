using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    public class TransactionHandleRawEngine_Tests
    {
        [Fact]
        public void Uncaught_raw_reentry_aborts_statement_and_cannot_escape_to_autocommit()
        {
            using var file = new TempFile();
            using (var engine = new LiteEngine(new EngineSettings { Filename = file }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                using var tx = db.BeginTransaction();
                var rows = tx.GetCollection("rows");
                IEnumerable<BsonDocument> Input()
                {
                    yield return new BsonDocument { ["_id"] = 1 };
                    engine.Commit();
                }
                Assert.ThrowsAny<InvalidOperationException>(() => rows.Insert(Input()));
                Assert.Equal(LiteTransactionState.Failed, tx.State);
                Assert.Throws<InvalidOperationException>(() => rows.Insert(new BsonDocument { ["_id"] = 2 }));
                Assert.Throws<InvalidOperationException>(tx.Commit);
                Assert.Equal(0, db.GetCollection("rows").Count());
                db.Dispose();
            }
            using var cold = new LiteDatabase(file);
            Assert.Equal(0, cold.GetCollection("rows").Count());
        }

        public class Entity
        {
            public int Id { get; set; }
            [BsonIgnore] public Action Reading;
            public int Value { get { Reading?.Invoke(); return 42; } set { } }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Raw_engine_reentry_from_mapping_or_bulk_input_cannot_complete_the_handle(bool bulk)
        {
            using var file = new TempFile();
            using (var engine = new LiteEngine(new EngineSettings { Filename = file }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.GetCollection("sentinel").Insert(new BsonDocument { ["_id"] = 9 });
                using var tx = db.BeginTransaction();
                var rows = tx.GetCollection<Entity>("rows");
                rows.Insert(new Entity { Id = 1 });
                void Check()
                {
                    Assert.ThrowsAny<InvalidOperationException>(() => engine.BeginTrans());
                    Assert.ThrowsAny<InvalidOperationException>(() => engine.Commit());
                    Assert.ThrowsAny<InvalidOperationException>(() => engine.Rollback());
                    Assert.ThrowsAny<InvalidOperationException>(() => engine.Insert("other", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32));
                    Assert.ThrowsAny<InvalidOperationException>(() => engine.Query("rows", new Query()));
                    Assert.ThrowsAny<InvalidOperationException>(engine.Dispose);
                    // The supported public facade is explicitly independent.
                    db.GetCollection("ordinary").Upsert(new BsonDocument { ["_id"] = 1 });
                }
                IEnumerable<Entity> Input() { Check(); yield return new Entity { Id = 2 }; }
                if (bulk) rows.Insert(Input());
                else rows.Insert(new Entity { Id = 2, Reading = Check });
                Assert.Equal(LiteTransactionState.Active, tx.State);
                Assert.Equal(2, rows.Count());
                Assert.Equal(2, rows.UpdateMany("{ Value: 43 }", "Value = 42"));
                Assert.Equal(1, rows.DeleteMany("_id = 1"));
                Assert.Equal(1, rows.DeleteMany("Value = 43"));
                tx.Rollback();
                Assert.Equal(1, db.GetCollection("ordinary").Count());
            }
            using var cold = new LiteDatabase(file);
            Assert.Equal(0, cold.GetCollection("rows").Count());
            Assert.Equal(0, cold.GetCollection("other").Count());
            Assert.NotNull(cold.GetCollection("sentinel").FindById(9));
            Assert.Equal(1, cold.GetCollection("ordinary").Count());
        }
    

        // W1-13-1: a nested ordinary operation masks the handle binding but keeps its
        // execution frame. Raw Dispose from its input used to pass the bound-callback
        // guard and then drain the very handle call it runs inside, forever.
        [Fact]
        public void Raw_dispose_from_a_nested_ordinary_input_inside_a_handle_call_is_refused()
        {
            using var file = new TempFile();
            using var entered = new System.Threading.ManualResetEventSlim();
            Exception failure = null, refusal = null;
            // All engine work stays on this worker: a broken drain must never wedge the runner.
            var worker = new System.Threading.Thread(() => failure = Record.Exception(() =>
            {
                using (var engine = new LiteEngine(new EngineSettings { Filename = file }))
                using (var db = new LiteDatabase(engine, disposeOnClose: false))
                {
                    db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                    db.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 });
                    using var tx = db.BeginTransaction();
                    IEnumerable<BsonDocument> Inner()
                    {
                        entered.Set();
                        refusal = Record.Exception(engine.Dispose);
                        yield return new BsonDocument { ["_id"] = 2 };
                    }
                    IEnumerable<BsonDocument> Outer()
                    {
                        db.GetCollection("other").Insert(Inner());
                        yield return new BsonDocument { ["_id"] = 2 };
                    }
                    tx.GetCollection("rows").Insert(Outer());
                    Assert.Equal(LiteTransactionState.Active, tx.State);
                    tx.Commit();
                    Assert.NotNull(db.GetCollection("rows").FindById(2));
                    Assert.NotNull(db.GetCollection("other").FindById(2));
                }
            })) { IsBackground = true };
            worker.Start();
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)), "The nested input never ran. " + failure);
            Assert.True(worker.Join(TimeSpan.FromSeconds(30)), "Raw Dispose waited for its own handle call.");
            Assert.Null(failure);
            Assert.IsType<InvalidOperationException>(refusal);
            for (var pass = 0; pass < 2; pass++)
            {
                using var cold = new LiteDatabase(file);
                Assert.Equal(2, cold.GetCollection("rows").Count());
                Assert.Equal(2, cold.GetCollection("other").Count());
            }
        }
    }
}
