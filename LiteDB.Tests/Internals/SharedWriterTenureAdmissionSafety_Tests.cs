#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    [Collection("SharedOneFilePublication")]
    public class SharedWriterTenureAdmissionSafety_Tests
    {
        [OneFileTheory]
        [InlineData(false)] [InlineData(true)]
        public void Nested_calls_join_the_current_transaction_while_a_same_or_sibling_facade_waits_at_native_main(bool sibling)
        {
            using var files = new SharedOneFilePublicationFixture();
            using (var engine = new SharedEngine(files.Settings))
            using (var peer = new SharedEngine(files.Settings))
            using (var input = new ManualResetEventSlim())
            using (var waiting = new ManualResetEventSlim())
            {
                var target = sibling ? peer : engine;
                var turnstile = Field<SharedMutexTurnstile>(target, "_turnstile");
                turnstile.BeforeMainWait = () => waiting.Set();
                Exception failure = null;
                var waiter = new Thread(() => failure = Record.Exception(() =>
                {
                    input.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                    target.BeginTrans().Should().BeTrue();
                    target.Update("docs", new[] { Row(2, 2) }).Should().Be(1);
                    target.Commit().Should().BeTrue();
                })) { IsBackground = true };
                waiter.Start();
                IEnumerable<BsonDocument> Input()
                {
                    input.Set();
                    waiting.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("the reserved waiter reached its actual native main wait");
                    engine.BeginTrans().Should().BeFalse();
                    engine.Update("docs", new[] { Row(1, 1) }).Should().Be(1);
                    using var nested = engine.Query("sentinel", new Query());
                    nested.Read().Should().BeTrue();
                    nested.Current.AsDocument.As<object>().Should().BeEquivalentTo(Row(42, 9));
                    ((Action)(() => peer.BeginTrans())).Should().Throw<InvalidOperationException>(
                        "a sibling callback cannot wait for the current callback's own native ownership");
                    yield return Row(1000, 1);
                }
                try { engine.Insert("admitted", Input(), BsonAutoId.Int32).Should().Be(1); }
                finally { input.Set(); waiter.Join(TimeSpan.FromSeconds(10)).Should().BeTrue(); turnstile.BeforeMainWait = null; }
                failure.Should().BeNull();
            }
            using var cold = new LiteDatabase(files.Filename);
            cold.GetCollection("docs").FindAll().Should().BeEquivalentTo(Enumerable.Range(1, 160).Select(id => Row(id, id == 1 ? 1 : id == 2 ? 2 : 0)));
            cold.GetCollection("docs").Find(Query.EQ("value", 1)).Should().BeEquivalentTo(new[] { Row(1, 1) });
            cold.GetCollection("docs").Find(Query.EQ("value", 2)).Should().BeEquivalentTo(new[] { Row(2, 2) });
            cold.GetCollection("admitted").FindAll().Should().BeEquivalentTo(new[] { Row(1000, 1) });
            cold.GetCollection("sentinel").FindAll().Should().BeEquivalentTo(new[] { Row(42, 9) });
        }
    }
}
#endif
