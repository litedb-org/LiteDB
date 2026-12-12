#if NET8_0_OR_GREATER
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Issues;
using Xunit;

namespace LiteDB.Tests.Internals
{
    /// <summary>
    /// EnsureIndex decides whether an existing index satisfies the request on the writer's
    /// view: a client's `$indexes` read can be capped below a pending index or predate it.
    /// </summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class GroupCommitIndexEnsure_Tests
    {
        [Fact]
        public async Task Auto_named_unique_ensure_refuses_a_pending_non_unique_index_of_its_name()
        {
            // A1-1-01: A's non-unique index "value" is appended and its locks released, but its
            // barrier is held, so B's capped `$indexes` read cannot see it. B's auto-named unique
            // ensure must still refuse it on the writer's view instead of reporting it ensured.
            using var file = new TempFile();
            SeedRows(file.Filename);
            using var first = new LiteDatabase(file.Filename);
            using var second = new LiteDatabase(file.Filename);
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var dependent = new ManualResetEventSlim();
            var firstThread = 0;
            var secondThread = 0;
            EngineState.SimulateProcessCrash = point =>
            {
                var thread = Environment.CurrentManagedThreadId;
                if (point == "wal-before-durable-flush" && thread == Volatile.Read(ref firstThread))
                {
                    held.Set();
                    release.Wait(TimeSpan.FromSeconds(15)).Should().BeTrue();
                }
                if (point == "wal-before-ticket-completion" && thread == Volatile.Read(ref secondThread)) dependent.Set();
            };
            Task<Exception> pending = null, unique = null;
            try
            {
                pending = Run(() =>
                {
                    Volatile.Write(ref firstThread, Environment.CurrentManagedThreadId);
                    first.GetCollection("rows").EnsureIndex("value", BsonExpression.Create("$.value"), unique: false).Should().BeTrue();
                });
                held.Wait(TimeSpan.FromSeconds(15)).Should().BeTrue();
                second.GetCollection("$indexes").Find(Query.EQ("name", "value")).Should().BeEmpty("readers are capped below the pending index");
                unique = Run(() =>
                {
                    Volatile.Write(ref secondThread, Environment.CurrentManagedThreadId);
                    second.GetCollection("rows").EnsureIndex(BsonExpression.Create("$.value"), unique: true);
                });
                // B reached the writer's view and now waits for A's barrier, as any dependent does.
                dependent.Wait(TimeSpan.FromSeconds(15)).Should().BeTrue();
                release.Set();
                await Completes(pending);
                (await pending).Should().BeNull();
                await Completes(unique);
                (await unique).Should().BeOfType<LiteException>()
                    .Which.ErrorCode.Should().Be(LiteException.INDEX_ALREADY_EXIST);
            }
            finally
            {
                release.Set();
                try { await Completes(Task.WhenAll(new[] { pending, unique }.Where(task => task != null))); }
                finally { EngineState.SimulateProcessCrash = null; }
            }

            VerifyNonUniqueIndex(second);
            // A non-unique request is satisfied by the existing non-unique index.
            second.GetCollection("rows").EnsureIndex(BsonExpression.Create("$.value"), unique: false).Should().BeFalse();
            first.Dispose();
            second.Dispose();
            for (var open = 0; open < 2; open++)
            {
                using var reopened = new LiteDatabase(file.Filename);
                VerifyNonUniqueIndex(reopened);
            }
        }

        [Fact]
        public async Task Auto_named_unique_ensure_from_an_older_snapshot_refuses_a_non_unique_index_of_its_name()
        {
            // A1-1-01, older-snapshot form: B's explicit transaction read `$indexes` before A
            // published its non-unique index "value". B's later auto-named unique ensure must not
            // accept that index, and B must not commit a duplicate key through it.
            using var file = new TempFile();
            SeedRows(file.Filename);
            using var first = new LiteDatabase(file.Filename);
            using var second = new LiteDatabase(file.Filename);
            using var ready = new ManualResetEventSlim();
            var outcome = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstThread = Environment.CurrentManagedThreadId;
            EngineState.SimulateProcessCrash = point =>
            {
                if (point != "wal-after-index-confirmation" || Environment.CurrentManagedThreadId != firstThread || ready.IsSet) return;
                Task.Run(() =>
                {
                    try
                    {
                        second.BeginTrans().Should().BeTrue();
                        // Establish the read snapshot before A publishes.
                        second.GetCollection("$indexes").FindAll().ToArray();
                        ready.Set();
                        var rows = second.GetCollection("rows");
                        rows.EnsureIndex(BsonExpression.Create("$.value"), unique: true);
                        rows.Insert(new BsonDocument { ["_id"] = 2, ["value"] = 1 });
                        second.Commit().Should().BeTrue();
                        outcome.SetResult(null);
                    }
                    catch (Exception error) { outcome.SetResult(error); }
                });
                ready.Wait(TimeSpan.FromSeconds(15)).Should().BeTrue();
            };
            try
            {
                first.GetCollection("rows").EnsureIndex("value", BsonExpression.Create("$.value"), unique: false).Should().BeTrue();
                var error = await outcome.Task.WaitAsync(TimeSpan.FromSeconds(20));
                error.Should().BeOfType<LiteException>("the unique request must fail instead of committing a duplicate")
                    .Which.ErrorCode.Should().Be(LiteException.INDEX_ALREADY_EXIST);
            }
            finally { EngineState.SimulateProcessCrash = null; }

            VerifyNonUniqueIndex(first);
            first.Dispose();
            second.Dispose();
            using var reopened = new LiteDatabase(file.Filename);
            VerifyNonUniqueIndex(reopened);
        }

        private static void SeedRows(string filename)
        {
            using var seed = new LiteDatabase(filename);
            seed.CheckpointSize = 0;
            seed.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1, ["value"] = 1 });
            seed.Checkpoint();
        }

        private static void VerifyNonUniqueIndex(LiteDatabase db)
        {
            var rows = db.GetCollection("rows");
            rows.FindAll().Select(row => row["_id"].AsInt32).Should().Equal(1);
            db.GetCollection("$indexes").Find(Query.EQ("name", "value")).Should().ContainSingle()
                .Which["unique"].AsBoolean.Should().BeFalse();
            Action ensure = () => rows.EnsureIndex(BsonExpression.Create("$.value"), unique: true);
            ensure.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_ALREADY_EXIST);
            Action named = () => rows.EnsureIndex("value", BsonExpression.Create("$.value"), unique: true);
            named.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_ALREADY_EXIST);
        }

        private static Task<Exception> Run(Action action) => Task.Factory.StartNew(() =>
        {
            try { action(); return null; }
            catch (Exception error) { return error; }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        private static async Task Completes(Task task)
        {
            (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(20)))).Should().BeSameAs(task);
            await task;
        }
    }
}
#endif
