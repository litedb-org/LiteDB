#if !NETFRAMEWORK && (DEBUG || TESTING)
#pragma warning disable LITEDB_EXPERIMENTAL_COORDINATOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Coordinated;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary><see cref="Thread.Interrupt"/> while a call waits for the coordinator, which stays healthy.</summary>
    [Collection(CoordinatorPlatform_Tests.Collection)]
    public class CoordinatorInterrupt_Tests
    {
        [Theory]
        [InlineData("insert")]
        [InlineData("delete")]
        [InlineData("query")]
        public void An_interrupted_call_ends_the_transaction_of_its_thread(string operation)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var db = new LiteDatabase(client, disposeOnClose: false);
            var docs = db.GetCollection("docs");
            docs.Insert(Doc(1));
            using var answering = new ManualResetEventSlim();
            using var interrupted = new ManualResetEventSlim();
            Exception first = null, next = null;
            var thread = new Thread(() =>
            {
                db.BeginTrans();
                docs.Insert(Doc(2));
                CoordinatorHost.BeforeReply = running =>
                {
                    if (running != operation) return;
                    answering.Set();
                    interrupted.Wait(TimeSpan.FromSeconds(60));
                };
                first = Record.Exception(() =>
                {
                    if (operation == "insert") docs.Insert(Doc(3));
                    else if (operation == "delete") docs.Delete(2);
                    else docs.FindById(2);
                });
                CoordinatorHost.BeforeReply = null;
                interrupted.Set();
                next = Record.Exception(() => docs.Delete(1));
            }) { IsBackground = true };
            try
            {
                thread.Start();
                answering.Wait(TimeSpan.FromSeconds(60)).Should().BeTrue();
                thread.Interrupt();
                thread.Join(TimeSpan.FromSeconds(60)).Should().BeTrue();
            }
            finally { CoordinatorHost.BeforeReply = null; }

            first.Should().BeOfType<ThreadInterruptedException>();
            next.Should().BeOfType<LiteException>().Which.Message.Should().Contain("transaction was aborted");
            docs.FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1);
        }

        [Theory]
        [InlineData("commit")]
        [InlineData("rollback")]
        [InlineData("delete")]
        public void A_source_cannot_hide_an_interrupt_that_ended_the_transaction(string nested)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var db = new LiteDatabase(client, disposeOnClose: false);
            var docs = db.GetCollection("docs");
            docs.Insert(Doc(1));
            db.BeginTrans();
            Exception inner = null;
            using var interrupted = new ManualResetEventSlim();
            // The answer must not be there before the interrupt.
            CoordinatorHost.BeforeReply = operation => { if (operation == nested) interrupted.Wait(TimeSpan.FromSeconds(60)); };
            Action insert = () => docs.Insert(Source());
            try { insert.Should().Throw<InvalidOperationException>(); }
            finally { CoordinatorHost.BeforeReply = null; }
            Action next = () => docs.Delete(1);
            inner.Should().BeOfType<ThreadInterruptedException>();
            next.Should().Throw<LiteException>().WithMessage("*transaction was aborted*");
            docs.Count().Should().Be(1);

            IEnumerable<BsonDocument> Source()
            {
                yield return Doc(3);
                Thread.CurrentThread.Interrupt();
                inner = Record.Exception(() =>
                {
                    if (nested == "delete") docs.Delete(1);
                    else if (nested == "commit") db.Commit();
                    else db.Rollback();
                });
                interrupted.Set();
                throw new InvalidOperationException("of the source");
            }
        }

        [Theory]
        [InlineData("grant")]
        [InlineData("held")]
        public void An_interrupted_read_does_not_hold_up_the_coordinator_or_the_next_read(string reply)
        {
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            using var db = new LiteDatabase(client, disposeOnClose: false);
            using var hostDb = new LiteDatabase(host, disposeOnClose: false);
            var docs = db.GetCollection("docs");
            docs.Insert(Doc(1));
            // Without the status page the coordinator grants each snapshot and waits until it is open.
            var page = typeof(CoordinatorClient).GetField("_page", BindingFlags.NonPublic | BindingFlags.Instance);
            ((IDisposable)page.GetValue(client.ClientForTests))?.Dispose();
            page.SetValue(client.ClientForTests, null);
            using var answering = new ManualResetEventSlim();
            using var interrupted = new ManualResetEventSlim();
            CoordinatorHost.BeforeReply = operation =>
            {
                if (operation != reply) return;
                answering.Set();
                interrupted.Wait(TimeSpan.FromSeconds(60));
            };
            Exception error = null;
            var thread = new Thread(() => error = Record.Exception(() => docs.Count())) { IsBackground = true };
            try
            {
                thread.Start();
                answering.Wait(TimeSpan.FromSeconds(60)).Should().BeTrue();
                thread.Interrupt();
                thread.Join(TimeSpan.FromSeconds(60)).Should().BeTrue();
            }
            finally
            {
                CoordinatorHost.BeforeReply = null;
                interrupted.Set();
            }

            error.Should().BeOfType<ThreadInterruptedException>();
            var clock = Stopwatch.StartNew();
            hostDb.GetCollection("docs").Insert(Doc(2));
            // An abandoned grant ends after ten seconds.
            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8));
            docs.Count().Should().Be(2);
        }

        private static BsonDocument Doc(int id) => new BsonDocument { ["_id"] = id };
    }
}
#endif
