using System;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Tests.Engine.TransactionHandleCooperativeWait_Tests;

namespace LiteDB.Tests.Engine
{
    /// <summary><c>catch { tx.Rollback(); throw; }</c> keeps the error of the statement that ended the handle.</summary>
    public class TransactionHandleRepeatedRollback_Tests
    {
        private static LiteDatabase Open(TempFile file, string mode) => new LiteDatabase($"Filename={file.Filename};Connection={mode}");

        [Theory]
        [InlineData("Direct")]
        [InlineData("Shared")]
        public void Rollback_in_a_catch_block_keeps_the_original_error(string mode)
        {
            using var file = new TempFile();
            using var db = Open(file, mode);
            db.GetCollection("o").Insert(Row(1));
            var error = Assert.Throws<LiteException>(() =>
            {
                using var tx = db.BeginTransaction();
                try
                {
                    tx.GetCollection("o").Insert(Row(2));
                    tx.GetCollection("o").Insert(Row(1));
                    tx.Commit();
                }
                catch
                {
                    Assert.Equal(LiteTransactionState.Failed, tx.State);
                    tx.Rollback();
                    Assert.Equal(LiteTransactionState.Failed, tx.State);
                    throw;
                }
            });
            Assert.Equal(LiteException.INDEX_DUPLICATE_KEY, error.ErrorCode);
            Assert.Equal(1, db.GetCollection("o").Count());
        }

        [Theory]
        [InlineData("Direct")]
        [InlineData("Shared")]
        public void Rollback_after_a_rollback_does_nothing(string mode)
        {
            using var file = new TempFile();
            using var db = Open(file, mode);
            using var tx = db.BeginTransaction();
            tx.GetCollection("o").Insert(Row(1));
            tx.Rollback();
            tx.Rollback();
            tx.Dispose();
            tx.Rollback();
            Assert.Equal(LiteTransactionState.RolledBack, tx.State);
            Assert.Equal(0, db.GetCollection("o").Count());
        }

        [Fact]
        public void Rollback_after_a_commit_is_refused()
        {
            using var file = new TempFile();
            using var db = Open(file, "Direct");
            using var tx = db.BeginTransaction();
            tx.GetCollection("o").Insert(Row(1));
            tx.Commit();
            Assert.Throws<InvalidOperationException>(() => tx.Rollback());
            Assert.Equal(LiteTransactionState.Committed, tx.State);
            Assert.Equal(1, db.GetCollection("o").Count());
        }
    }
}
