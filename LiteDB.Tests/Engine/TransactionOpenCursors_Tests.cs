using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    public class TransactionOpenCursors_Tests
    {
        // An abandoned Shared result is disposed by the cleanup worker, not by its transaction's
        // thread. Here the transaction's thread keeps opening cursors while another thread
        // disposes them, so registration and removal really overlap; the count must stay exact.
        [Fact]
        public void Cursors_disposed_on_another_thread_keep_the_transaction_count_exact()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new System.IO.MemoryStream() });
            engine.Insert("docs", Enumerable.Range(1, 4).Select(id => new BsonDocument { ["_id"] = id }), BsonAutoId.Int32);
            engine.BeginTrans().Should().BeTrue();
            const int Cursors = 20000;
            var opened = new BlockingCollection<IBsonDataReader>();
            Exception error = null;
            var disposer = new Thread(() =>
            {
                try { foreach (var reader in opened.GetConsumingEnumerable()) reader.Dispose(); }
                catch (Exception ex) { error = ex; }
            }) { IsBackground = true };
            disposer.Start();
            try
            {
                for (var i = 0; i < Cursors; i++)
                {
                    var reader = engine.Query("docs", new Query());
                    reader.Read().Should().BeTrue();
                    opened.Add(reader);
                    // The owner also lists its cursors while the other thread removes them.
                    if (i % 16 == 0) ListCursors(engine).Should().OnlyContain(name => name == "docs" || name == "$open_cursors");
                }
            }
            finally { opened.CompleteAdding(); }
            disposer.Join(TimeSpan.FromMinutes(1)).Should().BeTrue();
            error.Should().BeNull("removal from another thread must not corrupt the transaction's cursor list");
            ListCursors(engine).Should().Equal(new[] { "$open_cursors" }, "only this query is still open");
            engine.Commit().Should().BeTrue("every cursor was disposed, so none may still count");
        }

        // The owner copies its open-cursor list (for $open_cursors) at the moment another thread
        // removes a cursor: the hook starts that removal between sizing and filling the copy and
        // waits until it has either finished or is blocked, so the interleaving is forced.
        [Fact]
        public void Removal_during_the_owners_copy_waits_for_the_copy()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new System.IO.MemoryStream() });
            engine.Insert("docs", Enumerable.Range(1, 4).Select(id => new BsonDocument { ["_id"] = id }), BsonAutoId.Int32);
            engine.BeginTrans().Should().BeTrue();
            var first = engine.Query("docs", new Query());
            var second = engine.Query("docs", new Query());
            var owner = Thread.CurrentThread;
            Thread remover = null;
            var hooked = 0;
            Exception error = null;
            TransactionService.CopyingOpenCursors = _ =>
            {
                if (Thread.CurrentThread != owner || Interlocked.Exchange(ref hooked, 1) != 0) return;
                remover = new Thread(() =>
                {
                    try { first.Dispose(); }
                    catch (Exception ex) { error = ex; }
                }) { IsBackground = true };
                remover.Start();
                SpinWait.SpinUntil(() => !remover.IsAlive || (remover.ThreadState & ThreadState.WaitSleepJoin) != 0,
                    TimeSpan.FromSeconds(10)).Should().BeTrue("the removal must have finished or be blocked on the list");
            };
            try
            {
                List<string> during = null;
                Action list = () => during = ListCursors(engine);
                list.Should().NotThrow("a removal must not change the list while its owner copies it");
                Volatile.Read(ref hooked).Should().Be(1, "the hook must have forced the interleaving");
                during.Should().Equal(new[] { "docs", "docs", "$open_cursors" }, "the copy shows the cursors open when it started");
            }
            finally
            {
                TransactionService.CopyingOpenCursors = null;
                remover?.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
            }
            error.Should().BeNull();
            ListCursors(engine).Should().Equal(new[] { "docs", "$open_cursors" }, "the removal completed after the copy");
            second.Dispose();
            engine.Commit().Should().BeTrue();
        }

        private static List<string> ListCursors(LiteEngine engine)
        {
            var names = new List<string>();
            using (var open = engine.Query("$open_cursors", new Query()))
                while (open.Read()) names.Add(open.Current["collection"].AsString);
            return names;
        }
    }
}
