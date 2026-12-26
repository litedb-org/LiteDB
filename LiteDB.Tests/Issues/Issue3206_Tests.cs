using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Every admission lease is returned exactly once. The defect needs ARM64 without LSE atomics: Native AOT
    /// for Linux and Windows, or the JIT with DOTNET_EnableArm64Atomics=0. The first tests guard the rule on
    /// every platform by forcing each order and by racing two removals; the last two reproduce the defect itself.
    /// </summary>
    public class Issue3206_Tests
    {
        private static bool Arm64 => RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

        [Fact]
        public void The_claim_decides_even_if_the_slot_says_otherwise()
        {
            var registry = new TransactionRegistry();
            var transaction = Transaction();
            registry.Add(transaction);

            // What the owner of the removal saw on ARM64: the slot is empty, but not through a swap it believes in.
            Slots(registry)[0] = null;

            registry.Remove(transaction).Should().BeTrue("nobody else has returned this lease");
            registry.Remove(transaction).Should().BeFalse("the lease is returned once");
            Count(registry).Should().Be(0);
        }

        [Fact]
        public void A_second_removal_leaves_the_next_owner_of_the_slot_alone()
        {
            var registry = new TransactionRegistry();
            TransactionService first = Transaction(), second = Transaction();
            registry.Add(first);
            registry.Remove(first).Should().BeTrue();
            registry.Add(second);
            Slots(registry)[0].Should().BeSameAs(second, "the slot is reused");

            registry.Remove(first).Should().BeFalse();

            registry.Snapshot().Should().Equal(second);
            registry.Remove(second).Should().BeTrue();
            Count(registry).Should().Be(0);
        }

        [Fact]
        public void A_removal_that_overtakes_another_does_not_return_the_lease_again()
        {
            var registry = new TransactionRegistry();
            TransactionService first = Transaction(), second = Transaction();
            registry.Add(first);
            var again = true;
            At(registry, "claimed", () =>
            {
                again = registry.Remove(first);
                registry.Add(second); // cannot take the slot that is not empty yet
            });

            registry.Remove(first).Should().BeTrue();

            again.Should().BeFalse();
            registry.Snapshot().Should().Equal(second);
            Count(registry).Should().Be(1);
        }

        [Fact]
        public void Closing_during_a_removal_leaves_the_lease_to_the_removal()
        {
            var registry = new TransactionRegistry();
            TransactionService removed = Transaction(), open = Transaction();
            registry.Add(removed);
            registry.Add(open);
            ICollection<TransactionService> closed = null;
            At(registry, "claimed", () => closed = registry.Close());

            registry.Remove(removed).Should().BeTrue();

            closed.Should().Equal(open);
            registry.Remove(open).Should().BeFalse("closing took it");
            Count(registry).Should().Be(0);
        }

        [Fact]
        public void A_removal_during_closing_takes_the_lease_once()
        {
            var registry = new TransactionRegistry();
            var transaction = Transaction();
            registry.Add(transaction);
            var removed = false;
            At(registry, "drained", () => removed = registry.Remove(transaction));

            registry.Close().Should().BeEmpty();

            removed.Should().BeTrue();
            registry.Remove(transaction).Should().BeFalse();
            Count(registry).Should().Be(0);
        }

        [Fact]
        public void A_publication_that_closing_missed_takes_itself_back()
        {
            var registry = new TransactionRegistry();
            var transaction = Transaction();
            At(registry, "publishing", () => registry.Close().Should().BeEmpty());

            registry.Invoking(r => r.Add(transaction)).Should().Throw<ObjectDisposedException>();

            registry.Snapshot().Should().BeEmpty();
            registry.Remove(transaction).Should().BeFalse("closing never saw it, and it has taken itself back");
            Count(registry).Should().Be(0);
        }

        [Fact]
        public void A_removal_does_not_strand_a_late_publication_in_the_slot_that_closing_emptied()
        {
            var registry = new TransactionRegistry();
            TransactionService removed = Transaction(), late = Transaction();
            registry.Add(removed);
            using var publishing = new ManualResetEventSlim();
            using var closed = new ManualResetEventSlim();
            At(registry, "publishing", () =>
            {
                publishing.Set();
                closed.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            });
            var adding = Task.Factory.StartNew(() => registry.Add(late), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            publishing.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            At(registry, "claimed", () =>
            {
                registry.Close().Should().BeEmpty();
                closed.Set();
                adding.Invoking(task => task.Wait(TimeSpan.FromSeconds(30))).Should().Throw<ObjectDisposedException>();
            });

            registry.Remove(removed).Should().BeTrue();

            registry.Remove(late).Should().BeFalse();
            registry.Snapshot().Should().BeEmpty();
            Count(registry).Should().Be(0);
        }

        [Fact]
        public void Two_threads_removing_the_same_transaction_have_exactly_one_winner()
        {
            // Guards that the claim is one atomic step, which no forced order can show.
            var registry = new TransactionRegistry();
            TransactionService contested = null;
            int round = 0, answered = 0, wins = 0;
            var other = Task.Factory.StartNew(() =>
            {
                for (var seen = 1; ; seen++)
                {
                    var wait = new SpinWait();
                    while (Volatile.Read(ref round) != seen) wait.SpinOnce();
                    if (contested == null) return;
                    if (registry.Remove(contested)) Interlocked.Increment(ref wins);
                    Volatile.Write(ref answered, seen);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var wrong = new List<int>();
            var clock = Stopwatch.StartNew();

            while (clock.Elapsed < TimeSpan.FromSeconds(1) && wrong.Count == 0)
            {
                registry.Add(contested = Transaction());
                wins = 0;
                var current = round + 1;
                Volatile.Write(ref round, current);
                if (registry.Remove(contested)) Interlocked.Increment(ref wins);
                var wait = new SpinWait();
                while (Volatile.Read(ref answered) != current) wait.SpinOnce();
                if (wins != 1) wrong.Add(wins);
            }
            contested = null;
            Volatile.Write(ref round, round + 1);
            other.Wait();

            wrong.Should().BeEmpty("one of the two removals returns the lease, in each of {0} rounds", round);
            registry.Snapshot().Should().BeEmpty();
            Count(registry).Should().Be(0);
        }

        [Theory]
        [InlineData("full")]
        [InlineData("before publication")]
        [InlineData("closing")]
        public void A_registration_that_fails_returns_its_own_lease_and_no_other(string failure)
        {
            using var file = new TempFile();
            var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            using var db = new LiteDatabase(engine);
            var rows = db.GetCollection("rows");
            rows.Insert(new[] { new BsonDocument { ["_id"] = 1 }, new BsonDocument { ["_id"] = 2 } });
            var registry = (TransactionRegistry)Field(engine.GetMonitor(), "_transactions");
            var locker = (LockService)Field(engine, "_locker");
            // Open readers of the same thread: their leases are counted under the same owner.
            var readers = Enumerable.Range(0, failure == "full" ? 100 : 1).Select(_ => rows.Query().ExecuteReader()).ToList();
            var leases = locker.TransactionsCount;
            leases.Should().Be(readers.Count);
            if (failure == "before publication") At(registry, "publishing", () => throw new InvalidOperationException("injected"));
            if (failure == "closing") At(registry, "publishing", engine.GetMonitor().Dispose);

            Action query = () => rows.Query().ExecuteReader();
            if (failure == "full") query.Should().Throw<LiteException>().WithMessage("Maximum number of transactions reached");
            if (failure == "before publication") query.Should().Throw<InvalidOperationException>().WithMessage("injected");
            if (failure == "closing") query.Should().Throw<ObjectDisposedException>();

            // The engine's close returns the lease of the open reader too.
            locker.TransactionsCount.Should().Be(failure == "closing" ? 0 : leases, "the failed call returns what it took");
            if (failure == "closing") return;
            Count(registry).Should().Be(readers.Count);
            var held = new List<int>();
            registry.RegistrationStage = stage => { if (stage == "claimed") held.Add(locker.TransactionsCount); };
            readers.ForEach(reader => reader.Dispose());
            held.Should().Equal(Enumerable.Range(1, leases).Reverse(), "a lease is returned after its registration is gone");
            locker.TransactionsCount.Should().Be(0);
        }

        [Fact]
        public void Every_removal_by_the_only_owner_succeeds_while_objects_move()
        {
            // Independent of LiteDB's I/O: many threads register and remove while the collector moves the
            // transactions. One removal in several million went wrong, so this only proves something on ARM64.
            var registry = new TransactionRegistry();
            var duration = TimeSpan.FromSeconds(Arm64 ? 10 : 1);
            var clock = Stopwatch.StartNew();
            long missed = 0, removals = 0;
            var tasks = Enumerable.Range(0, 16).Select(_ => Task.Factory.StartNew(() =>
            {
                var survivors = new object[2000];
                long done = 0;
                while (clock.Elapsed < duration && Volatile.Read(ref missed) == 0)
                {
                    for (var n = 0; n < 1000; n++, done++)
                    {
                        var transaction = Transaction();
                        registry.Add(transaction);
                        for (var g = 0; g < 8; g++) survivors[(done * 8 + g) % survivors.Length] = new byte[64];
                        if (!registry.Remove(transaction)) Interlocked.Increment(ref missed);
                    }
                }
                Interlocked.Add(ref removals, done);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

            Task.WaitAll(tasks);

            missed.Should().Be(0, "each of the {0} removals was done by the transaction's only owner", removals);
            registry.Snapshot().Should().BeEmpty();
            Count(registry).Should().Be(0);
        }

        [Fact]
        public void Readers_beside_a_writer_leave_no_lease_behind()
        {
            using var file = new TempFile();
            var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            using var db = new LiteDatabase(engine);
            db.CheckpointSize = 100;
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 0, ["payload"] = "reader control" });
            var duration = TimeSpan.FromSeconds(Arm64 ? 20 : 1);
            var clock = Stopwatch.StartNew();
            var errors = new ConcurrentQueue<Exception>();
            var readers = Enumerable.Range(0, 16).Select(_ => Task.Factory.StartNew(() =>
            {
                try
                {
                    while (clock.Elapsed < duration)
                    {
                        if (rows.FindById(0)["payload"].AsString != "reader control") throw new Exception("wrong document");
                    }
                }
                catch (Exception ex) { errors.Enqueue(ex); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

            for (var id = 1; clock.Elapsed < duration; id++)
            {
                rows.Insert(new BsonDocument { ["_id"] = id, ["payload"] = new string((char)('A' + id % 26), 4000) });
            }
            Task.WaitAll(readers);

            errors.Should().BeEmpty();
            var registry = (TransactionRegistry)Field(Field(engine, "_monitor"), "_transactions");
            registry.Snapshot().Should().BeEmpty("no operation is running");
            Count(registry).Should().Be(0);
            ((LockService)Field(engine, "_locker")).TransactionsCount.Should().Be(0,
                "a lease that nobody returns blocks every later truncating checkpoint and rebuild");
        }

        /// <summary>Run an action once, the first time an operation reaches the stage.</summary>
        private static void At(TransactionRegistry registry, string stage, Action action) => registry.RegistrationStage = reached =>
        {
            if (reached != stage) return;
            registry.RegistrationStage = null;
            action();
        };

        /// <summary>The registry only needs the object and its claim, not an engine behind it.</summary>
        private static TransactionService Transaction() =>
#if NETFRAMEWORK
            (TransactionService)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(TransactionService));
#else
            (TransactionService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(TransactionService));
#endif

        private static int Count(TransactionRegistry registry) => (int)Field(registry, "_count");

        private static TransactionService[] Slots(TransactionRegistry registry) => (TransactionService[])Field(registry, "_slots");

        private static object Field(object target, string name) =>
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
    }
}
