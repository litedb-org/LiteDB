#if DEBUG || TESTING
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Internals;
using Xunit;
using static LiteDB.Tests.Issues.Issue2821SavedCommit_Tests;

namespace LiteDB.Tests.Issues
{
    /// <summary>A failed rollback on an engine whose log sync failed, and which wrote the log again before it stopped.</summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class Issue2803FailedSync_Tests
    {
        /// <summary>
        /// The sync of another thread fails in the middle of a statement, which then fails itself. Its rollback writes nothing
        /// behind the log that was written again, and the caller hears of both errors.
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void Rollback_after_a_failed_sync_leaves_the_log_that_was_written_again(string password)
        {
            const int EIO = 5;
            using var file = new SeededFile(password);
            byte[] log = null;
            using (var engine = new LiteEngine(file.Settings(durable: true)))
            {
                engine.Pragma(Pragmas.CHECKPOINT, 0);
                engine.Insert("rows", new[] { Row(100) }, BsonAutoId.Int32);
                var rewrites = 0;
                // Not before: opening a reader of an encrypted log syncs it, too.
                var failing = false;
                Disk(engine).LogRewritten = (position, all) => rewrites++;
                Exception other = null;
                var first = new FormatException("the documents failed");
                IEnumerable<BsonDocument> Input()
                {
                    yield return Row(101);
                    failing = true;
                    var thread = new Thread(() => other = Record.Exception(() => engine.Insert("other", new[] { Row(1) }, BsonAutoId.Int32)));
                    thread.Start();
                    thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
                    log = TempFile.ReadAllBytesShared(file.Log);
                    throw first;
                }

                Exception failure;
                using (new SyncErrno(path => failing && path == file.Log ? EIO : 0)) failure = Record.Exception(() => engine.Insert("rows", Input(), BsonAutoId.Int32));

                other.Should().BeAssignableTo<IOException>();
                rewrites.Should().BeGreaterThan(0);
                failure.Should().BeSameAs(first);
                TempFile.ReadAllBytesShared(file.Log).Should().Equal(log);
                Record.Exception(() => engine.Insert("rows", new[] { Row(102) }, BsonAutoId.Int32)).Should().BeAssignableTo<IOException>();
            }
            using var db = new LiteDatabase(new LiteEngine(file.Settings(durable: true)));
            db.GetCollection("rows").Exists("_id = 100").Should().BeTrue();
            db.GetCollection("rows").Exists("_id >= 101").Should().BeFalse();
            db.GetCollection("rows").Insert(Row(103));
        }
    }
}
#endif
