using System;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>A refused call leaves a transaction handle active, and what ends the handle then fails.</summary>
    public partial class Issue2803_Tests
    {
        /// <summary>The commit is refused because a result is still open.</summary>
        private static Exception RefuseCommit(ILiteTransaction transaction)
        {
            var rows = transaction.GetCollection("rows");
            rows.Insert(Row(10, 20000));
            return Record.Exception(() =>
            {
                using var open = rows.FindAll().GetEnumerator();
                open.MoveNext();
                transaction.Commit();
            });
        }

        /// <summary>The handle has no using block of its own: the end of the database rolls it back.</summary>
        [Theory]
        [InlineData(false, null)]
        [InlineData(true, null)]
        [SharedLayouts(false)]
        [SharedLayouts(true)]
        public void Failed_rollback_of_a_closing_database_does_not_hide_a_refused_call(bool wentOn, bool? oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            var fault = new Fault(new IOException("injected rollback failure"));
            Exception first = null;

            var failure = Record.Exception(() =>
            {
                using var db = new LiteDatabase(oneFile == null ? (ILiteEngine)new LiteEngine(file.Settings()) : new SharedEngine(Sharing(file, oneFile.Value)));
                var transaction = db.BeginTransaction();
                first = RefuseCommit(transaction);
                if (wentOn) transaction.GetCollection("rows").Count().Should().Be(Rows + 1);
                ((LiteTransaction)transaction).Storage.SimulateDiskWriteFail = fault.Hit;
                if (!wentOn && first != null) throw first;
            });

            fault.Hits.Should().Be(1);
            first.Should().NotBeNull();
            if (wentOn) failure.Should().BeSameAs(fault.Error);
            else
            {
                failure.Should().BeSameAs(first);
                Attached(failure, fault.Error, "LiteDB.TransactionCleanupError");
            }
            file.Verify();
        }

        /// <summary>The rollback works, but another failure stops the core before the handle gives it back.</summary>
        [Theory]
        [SharedLayouts]
        public void Failed_release_of_a_disposed_handle_does_not_hide_a_refused_call(bool oneFile)
        {
            using var file = new Database(null);
            file.Seed();
            var release = new IOException("injected close failure");
            Exception first = null, failure;
            using (var engine = new SharedEngine(Sharing(file, oneFile)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                try
                {
                    failure = Record.Exception(() =>
                    {
                        using var transaction = db.BeginTransaction();
                        first = RefuseCommit(transaction);
                        EngineState.SimulateProcessCrash = stage =>
                        {
                            if (stage == "handle-after-release") ((EngineState)Field(Core(engine), "_state")).Stop(new IOException("injected failure of another thread"));
                        };
                        engine.OwnershipStage = stage => { if (stage == "core-closed") throw release; };
                        if (first != null) throw first;
                    });
                }
                finally
                {
                    EngineState.SimulateProcessCrash = null;
                    engine.OwnershipStage = null;
                }
            }

            first.Should().NotBeNull();
            failure.Should().BeSameAs(first);
            Attached(failure, release, ReleaseKey);
            file.Verify();
        }
    }
}
