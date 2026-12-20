#if NET8_0_OR_GREATER
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// AS2-PERF-03: streaming through a transaction handle must not allocate per row for its
    /// guards (captured delegates, a wait budget and a context binding per MoveNext/Current and
    /// per inner reader access). The guards themselves still run for every call.
    /// </summary>
    public class TransactionHandleStreamingAllocation_Tests
    {
        private const int Rows = 256;

        // Generous: the legacy explicit transaction is the control, and the handle's per-call
        // guards are allowed a small fixed cost per row (it was about 724 bytes).
        private const long PerRowBound = 96;

        [Fact]
        public void Handle_enumeration_allocates_close_to_a_legacy_transaction_per_row()
        {
            using var db = new LiteDatabase("Filename=:memory:");
            var rows = db.GetCollection("rows");
            rows.InsertBulk(Enumerable.Range(1, Rows).Select(i => new BsonDocument
                { ["_id"] = i, ["Payload"] = new string((char)('a' + i % 20), 8) }));

            using var handle = db.BeginTransaction();
            var bound = handle.GetCollection("rows");
            void Handle() => Scan(bound);
            Handle();
            Handle();
            var handleBytes = ThreadAllocation.Measure(Handle);
            handle.Rollback();

            db.BeginTrans().Should().BeTrue();
            void Legacy() => Scan(rows);
            Legacy();
            Legacy();
            var legacyBytes = ThreadAllocation.Measure(Legacy);
            db.Rollback().Should().BeTrue();

            ((handleBytes - legacyBytes) / Rows).Should().BeLessThan(PerRowBound,
                $"handle {handleBytes} bytes vs legacy {legacyBytes} bytes for {Rows} rows");
        }

        private static void Scan(ILiteCollection<BsonDocument> collection)
        {
            // Plain checks: an assertion object per row would dominate both counts.
            var count = 0;
            foreach (var row in collection.FindAll())
            {
                if (row["Payload"].AsString.Length != 8) throw new Xunit.Sdk.XunitException("payload changed");
                count++;
            }
            if (count != Rows) throw new Xunit.Sdk.XunitException($"read {count} rows");
        }
    }
}
#endif
