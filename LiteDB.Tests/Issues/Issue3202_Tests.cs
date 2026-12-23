using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// $transactions and $snapshots describe transactions of other threads while those run. That
    /// must never look like a damaged file: it stopped the engine and requested a rebuild (#3202).
    /// </summary>
    public class Issue3202_Tests
    {
        // A transaction disposes its snapshots one after the other when it ends, and is taken off the
        // engine's list later. The owner stands still in between here: with its first snapshot just
        // disposed, or after its commit. No race is needed.
        [Theory]
        [InlineData("$transactions", false)]
        [InlineData("$transactions", true)]
        [InlineData("$snapshots", false)]
        [InlineData("$snapshots", true)]
        public void Query_of_an_ending_transaction_leaves_engine_and_file_healthy(string source, bool committed)
        {
            using var file = new TempFile();
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var monitor = engine.GetMonitor();
                var docs = db.GetCollection("docs");
                docs.Insert(Document(1));
                db.BeginTrans().Should().BeTrue();
                docs.FindById(1)["_id"].AsInt32.Should().Be(1);
                var ending = monitor.GetThreadTransaction();
                if (committed)
                {
                    docs.Insert(Document(2));
                    ending.Commit();
                }
                else ending.Snapshots.Single().Dispose();

                List<BsonDocument> rows;
                try { rows = QueryOnOtherThread(db, source); }
                finally
                {
                    if (committed) monitor.ReleaseTransaction(ending);
                    else db.Commit().Should().BeTrue();
                }

                rows = rows.Where(x => x["transactionID"].AsInt32 == (int)ending.TransactionID).ToList();
                if (source == "$transactions") rows.Should().ContainSingle();
                rows.All(x => x[source == "$transactions" ? "modifiedPages" : "pagesInMemory"].AsInt32 == 0)
                    .Should().BeTrue("an ended transaction holds no pages");

                docs.Upsert(Document(2));
                docs.Insert(Document(3));
            }

            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0, "nothing was damaged");
            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, AutoRebuild = true }))
            {
                db.GetCollection("docs").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 2, 3);
            }
            Directory.GetFiles(Path.GetDirectoryName(Path.GetFullPath(file.Filename)),
                Path.GetFileNameWithoutExtension(file.Filename) + "*backup*").Should().BeEmpty("no rebuild was requested");
        }

        [Fact]
        public void Changed_pages_of_a_running_transaction_are_counted_from_another_thread()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("second").Insert(Enumerable.Range(1, 100).Select(Document));
            db.BeginTrans().Should().BeTrue();
            db.GetCollection("first").Insert(Enumerable.Range(1, 50).Select(Document));
            db.GetCollection("second").Insert(Document(101));
            db.GetCollection("second").FindAll().Should().HaveCount(101);
            var running = engine.GetMonitor().GetThreadTransaction();
            running.Snapshots.Sum(x => x.GetWritablePages(false, true).Count())
                .Should().BeGreaterThan(4, "the transaction also holds pages it only read");
            var expected = running.Snapshots.Sum(x => x.GetWritablePages(true, true).Count());
            expected.Should().BeGreaterThan(4);

            var row = QueryOnOtherThread(db, "$transactions").Single(x => x["transactionID"].AsInt32 == (int)running.TransactionID);

            row["modifiedPages"].AsInt32.Should().Be(expected);
            db.Commit().Should().BeTrue();
        }

        // Each row of $snapshots goes out before the next one is made, so the transaction can open a
        // snapshot in between: the same change another thread makes at any moment.
        [Fact]
        public void Snapshot_list_goes_on_when_its_transaction_opens_another_snapshot()
        {
            using var db = new LiteDatabase(new MemoryStream());
            db.BeginTrans().Should().BeTrue();
            db.GetCollection("first").Insert(Document(1));
            db.GetCollection("second").Insert(Document(1));
            var names = new List<string>();
            using (var reader = db.Execute("SELECT $ FROM $snapshots"))
            {
                reader.Read().Should().BeTrue();
                names.Add(reader.Current["collection"].AsString);
                db.GetCollection("third").Insert(Document(1));
                while (reader.Read()) names.Add(reader.Current["collection"].AsString);
            }

            names.Should().Contain(new[] { "first", "second" });
            db.Commit().Should().BeTrue();
            db.GetCollectionNames().Should().Contain("third");
        }

        [Fact]
        public void Copy_tries_again_when_the_collection_outgrew_the_array()
        {
            var source = new ChangingCollection(growingCopies: UnsynchronizedCopy.Attempts - 1);

            UnsynchronizedCopy.Of(source).Should().Equal(source.Items);

            source.Copies.Should().Be(UnsynchronizedCopy.Attempts);
        }

        [Fact]
        public void Copy_gives_up_after_its_last_attempt()
        {
            var source = new ChangingCollection(growingCopies: int.MaxValue);
            Action copy = () => UnsynchronizedCopy.Of(source);

            copy.Should().Throw<ArgumentException>();

            source.Copies.Should().Be(UnsynchronizedCopy.Attempts);
        }

        // Dictionary.Clear resets its two counters one after the other, so Count is negative in between
        // when an entry was removed before. This collection stands still in that state.
        [Fact]
        public void Copy_accepts_a_negative_count()
        {
            var source = new ChangingCollection(growingCopies: 0, reportedCount: -1);

            UnsynchronizedCopy.Of(source).Should().Equal("first");
        }

        [Fact]
        public void Copy_tries_again_when_the_array_was_not_visible_yet()
        {
            var source = new ChangingCollection(growingCopies: 1, failure: new NullReferenceException());

            UnsynchronizedCopy.Of(source).Should().Equal(source.Items);

            source.Copies.Should().Be(2);
        }

        [Fact]
        public void Copy_leaves_out_slots_without_an_item()
        {
            UnsynchronizedCopy.Of(new List<string> { "a", null, "b" }).Should().Equal("a", "b");
            UnsynchronizedCopy.Of(new List<string>()).Should().BeEmpty();
        }

        [Fact]
        public async Task Queries_beside_a_busy_writer_all_succeed()
        {
            const int Queries = 4000;
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("docs").Insert(Document(1));
            using var stop = new CancellationTokenSource();
            var commits = 0;
            var writer = Task.Factory.StartNew(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    db.BeginTrans();
                    foreach (var name in new[] { "docs", "a", "b", "c" }) db.GetCollection(name).Upsert(Document(1));
                    db.Commit();
                    Interlocked.Increment(ref commits);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            try
            {
                for (var i = 0; i < Queries || (Volatile.Read(ref commits) == 0 && !writer.IsCompleted); i++)
                {
                    foreach (var source in new[] { "$transactions", "$snapshots" })
                    {
                        using var reader = db.Execute("SELECT $ FROM " + source);
                        while (reader.Read()) { }
                    }
                }
            }
            finally
            {
                stop.Cancel();
                await writer;
            }

            commits.Should().BeGreaterThan(0);
            db.GetCollection("docs").Insert(Document(2));
        }

        private static BsonDocument Document(int id) => new BsonDocument { ["_id"] = id, ["text"] = new string('x', 500) };

        private static List<BsonDocument> QueryOnOtherThread(LiteDatabase db, string source) =>
            Task.Factory.StartNew(() =>
            {
                using var reader = db.Execute("SELECT $ FROM " + source);
                return reader.ToEnumerable().Select(x => x.AsDocument).ToList();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).GetAwaiter().GetResult();

        /// <summary>Grows far past the size it just reported, or fails, for a number of copies.</summary>
        private sealed class ChangingCollection : ICollection<string>
        {
            private readonly int _growingCopies;
            private readonly int? _reportedCount;
            private readonly Exception _failure;

            public ChangingCollection(int growingCopies, int? reportedCount = null, Exception failure = null)
            {
                _growingCopies = growingCopies;
                _reportedCount = reportedCount;
                _failure = failure;
            }

            public List<string> Items { get; } = new List<string> { "first" };
            public int Copies { get; private set; }
            public int Count => _reportedCount ?? this.Items.Count;
            public bool IsReadOnly => true;

            public void CopyTo(string[] array, int arrayIndex)
            {
                if (this.Copies++ < _growingCopies)
                {
                    if (_failure != null) throw _failure;
                    this.Items.AddRange(Enumerable.Repeat("more", array.Length));
                }
                this.Items.CopyTo(array, arrayIndex);
            }

            public void Add(string item) => throw new NotSupportedException();
            public void Clear() => throw new NotSupportedException();
            public bool Contains(string item) => throw new NotSupportedException();
            public bool Remove(string item) => throw new NotSupportedException();
            public IEnumerator<string> GetEnumerator() => this.Items.GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
        }
    }
}
