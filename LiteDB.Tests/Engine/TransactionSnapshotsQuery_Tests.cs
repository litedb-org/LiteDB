using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A $snapshots cursor enumerates the snapshots of running transactions while these go on: replacing a
    /// snapshot and the end of a transaction must not break the query.
    /// </summary>
    public class TransactionSnapshotsQuery_Tests
    {
        private static LiteEngine Open()
        {
            var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            for (var c = 0; c < 4; c++)
            {
                engine.Insert("c" + c, Enumerable.Range(1, 20).Select(i => Doc(i, i)), BsonAutoId.Int32);
            }
            return engine;
        }

        private static BsonDocument Doc(int id, int value) => new BsonDocument { ["_id"] = id, ["v"] = value };

        private static string Row(IBsonDataReader rows) => rows.Current["collection"].AsString + ":" + rows.Current["mode"].AsString;

        // retained: a cursor still reads the snapshot that is replaced, so the transaction keeps it.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Goes_on_when_its_own_transaction_replaces_a_snapshot(bool retained)
        {
            using var engine = Open();
            engine.BeginTrans().Should().BeTrue();
            var cursor = engine.Query("c0", new Query());
            cursor.Read().Should().BeTrue();
            if (!retained) cursor.Dispose();
            using (var other = engine.Query("c1", new Query())) other.Read().Should().BeTrue();

            var rows = new List<string>();
            using (var snapshots = engine.Query("$snapshots", new Query()))
            {
                snapshots.Read().Should().BeTrue();
                rows.Add(Row(snapshots));
                engine.Update("c0", new[] { Doc(1, 9) }).Should().Be(1);
                while (snapshots.Read()) rows.Add(Row(snapshots));
            }
            // The $snapshots cursor is itself open, so the transaction keeps the read snapshot either way.
            rows.Should().Equal("c0:Read", "c1:Read", "$snapshots:Read", "c0:Read");

            cursor.Dispose();
            engine.Commit().Should().BeTrue();
            using var check = engine.Query("c0", new Query { Where = { "_id = 1" } });
            check.Read().Should().BeTrue();
            check.Current["v"].AsInt32.Should().Be(9);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Goes_on_when_another_transaction_ends(bool commit)
        {
            using var engine = Open();
            using var ready = new ManualResetEventSlim();
            using var end = new ManualResetEventSlim();
            Exception failure = null;
            var writer = new Thread(() => failure = Record.Exception(() =>
            {
                engine.BeginTrans();
                for (var c = 0; c < 4; c++) engine.Update("c" + c, new[] { Doc(1, 9) });
                ready.Set();
                end.Wait();
                if (commit) engine.Commit(); else engine.Rollback();
            }));
            writer.Start();
            ready.Wait(TimeSpan.FromSeconds(60)).Should().BeTrue();

            var rows = new List<string>();
            using (var snapshots = engine.Query("$snapshots", new Query()))
            {
                snapshots.Read().Should().BeTrue();
                rows.Add(Row(snapshots));
                end.Set();
                writer.Join(TimeSpan.FromSeconds(60)).Should().BeTrue();
                while (snapshots.Read()) rows.Add(Row(snapshots));
            }
            failure.Should().BeNull();
            rows.Should().Contain("c0:Write").And.OnlyHaveUniqueItems();
            engine.Update("c0", new[] { Doc(1, 10) }).Should().Be(1);
        }
    }
}
