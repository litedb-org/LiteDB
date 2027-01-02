using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Tests.Engine.TransactionHandleCooperativeWait_Tests;

namespace LiteDB.Tests.Engine
{
    /// <summary>TIMEOUT belongs to a database: calls nested in a call on another one have their own.</summary>
    public class TransactionWaitBudgetDatabase_Tests
    {
        [Theory]
        [InlineData("shared")]
        [InlineData("shared-handle")]
        [InlineData("direct-handle")]
        public void Nested_call_on_another_database_does_not_use_the_spent_wait_of_the_outer_one(string outer)
        {
            using var fileA = new TempFile();
            using var fileB = new TempFile();
            using var a = new LiteDatabase($"Filename={fileA.Filename};Connection={(outer.StartsWith("shared") ? "Shared" : "Direct")}");
            using var engine = new LiteEngine(fileB.Filename);
            using var b = new LiteDatabase(engine, disposeOnClose: false);
            b.GetCollection("rows").Insert(Row(1));
            a.GetCollection("copy").Count();

            // Somebody holds the collection until the nested call waits for it.
            var holder = new object();
            var locker = Locker(engine);
            var waited = 0;
            var rows = Collection(engine, "rows");
            IEnumerable<BsonDocument> Source()
            {
                TransactionWaitBudget.Charge(TimeSpan.FromDays(1));
                locker.EnterTransaction(holder);
                locker.EnterLock("rows", holder);
                rows.BeforeWait = () => { if (waited++ == 0) locker.ExitLock("rows", holder); };
                b.GetCollection("rows").Insert(Row(2));
                rows.BeforeWait = null;
                locker.ExitTransaction(holder);
                yield return Row(1);
            }
            if (outer.EndsWith("handle"))
            {
                using var handle = a.BeginTransaction();
                handle.GetCollection("copy").Insert(Source());
                handle.Commit();
            }
            else a.GetCollection("copy").Insert(Source());

            Assert.Equal(1, waited);
            Assert.Equal(2, b.GetCollection("rows").Count());
            Assert.Equal(1, a.GetCollection("copy").Count());
        }

        // One file, in Direct also through a second connection (Shared refuses that): the nested call waits for
        // the same database and joins the budget around it.
        [Theory]
        [InlineData("Direct")]
        [InlineData("Shared")]
        public void Nested_call_on_the_same_database_joins_the_budget_of_the_outer_one(string mode)
        {
            using var file = new TempFile();
            using var first = new LiteDatabase($"Filename={file.Filename};Connection={mode}");
            using var second = mode == "Direct" ? new LiteDatabase(file.Filename) : null;
            first.GetCollection("rows").Insert(Row(1));
            TimeSpan? left = null;
            IEnumerable<BsonDocument> Inner()
            {
                left = TransactionWaitBudget.Remaining(TimeSpan.MaxValue);
                yield return Row(1);
            }
            IEnumerable<BsonDocument> Outer()
            {
                TransactionWaitBudget.Charge(TimeSpan.FromDays(1));
                if (mode == "Direct")
                {
                    using var nested = second.BeginTransaction();
                    nested.GetCollection("other").Insert(Inner());
                    nested.Commit();
                }
                else first.GetCollection("other").Insert(Inner());
                yield return Row(2);
            }
            if (mode == "Direct")
            {
                using var handle = first.BeginTransaction();
                handle.GetCollection("rows").Insert(Outer());
                handle.Commit();
            }
            else first.GetCollection("rows").Insert(Outer());
            Assert.Equal(TimeSpan.Zero, left);
        }
    }
}
