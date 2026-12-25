#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using FluentAssertions;
using LiteDB.Client.Shared;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    /// <summary>Shared linger slice S4: helpers of the exclusive handoff tests (child requesters, an idle participant here).</summary>
    public abstract class SharedLingerExclusiveFixture : SharedLingerDutyFixture
    {
        private readonly ITestOutputHelper _output;
        private readonly List<IDisposable> _children = new List<IDisposable>();

        private readonly TimeSpan _deadline = SharedExclusiveRequest.Deadline, _tail = SharedExclusiveRequest.ReleaseTail;
        private readonly long _overdue = SharedExclusiveRequest.OverdueMilliseconds;

        protected SharedLingerExclusiveFixture(ITestOutputHelper output) { _output = output; }

        public override void Dispose()
        {
            SharedIdleTicker.TickerStage = null;
            SharedExclusiveRequest.ExclusiveRequestStage = null;
            SharedExclusiveRequest.Deadline = _deadline;
            SharedExclusiveRequest.ReleaseTail = _tail;
            SharedExclusiveRequest.OverdueMilliseconds = _overdue;
            foreach (var child in _children)
            {
                try { child.Dispose(); }
                catch (Exception) { /* A failed test may have left a child behind; cleanup goes on. */ }
            }
            base.Dispose();
        }

        private protected SharedLingerExclusiveRequester Requester()
        {
            var requester = new SharedLingerExclusiveRequester(Filename);
            _children.Add(requester);
            return requester;
        }

        protected void Seed(int index = 0)
        {
            using var db = new LiteDatabase(Connection(0));
            var docs = db.GetCollection("docs");
            docs.Insert(Row(1));
            if (index == 0) return;
            docs.EnsureIndex("value");
            for (var i = 0; i < index; i++) docs.Insert(Row(100 + i, "indexed-" + i + new string('p', 500)));
        }

        private protected SharedMemoryReaderTable IdleTable(int linger = Lingering)
        {
            SharedMemoryReaderTable table;
            using (var db = new LiteDatabase(Connection(linger)))
            {
                Docs(db).Should().Contain("1=saved");
                table = Engine(db).MappedReaderTable;
            }
            table.Idle.Should().BeTrue();
            return table;
        }

        private protected static void Closed(SharedLingerExclusiveRequester requester) =>
            requester.Send("close").GetAwaiter().GetResult().Should().Be("closed");

        private protected void Report(SharedLingerExclusiveRequester.Result result) => _output.WriteLine("requester: " + result);

        /// <summary>
        /// Nobody owns this database's bootstrap mutex now, and nobody left it owned: a waited
        /// maintenance gave back every try. An abandoned mutex (its owner thread ended while owning it)
        /// is a leak too, so it does not count as free.
        /// </summary>
        private protected bool BootstrapFree()
        {
            // Named from the canonical path, as every participant names it.
            var canonical = DatabaseFileIdentity.CanonicalPath(System.IO.Path.GetFullPath(Filename));
            using var bootstrap = SharedMutexFactory.Create(SharedMutexNameFactory.CreateUsingSha1(SharedMemoryAuthority.PathFor(canonical)) + ".Bootstrap");
            try
            {
                if (!bootstrap.WaitOne(0)) return false;
                bootstrap.ReleaseMutex();
                return true;
            }
            catch (System.Threading.AbandonedMutexException)
            {
                bootstrap.ReleaseMutex();
                return false;
            }
        }

        /// <summary>
        /// The coordination file is a Ready authority with no live slot: what a handoff leaves (design
        /// 7.7, X12). Read from the file and probed with a lock descriptor of this test's own.
        /// </summary>
        private protected (bool Ready, int LiveSlots) AuthorityState()
        {
            var path = SharedMemoryAuthority.PathFor(Filename);
            byte[] bytes;
            using (var file = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
            {
                bytes = new byte[SharedMemoryLayout.Blocks];
                var read = 0;
                while (read < bytes.Length) { var n = file.Read(bytes, read, bytes.Length - read); if (n == 0) break; read += n; }
            }
            var header = SharedMemoryEnvelope.DecodeForReuse(bytes.AsSpan(0, SharedMemoryLayout.EnvelopeBytes).ToArray(), Filename);
            var ready = BitConverter.ToInt64(bytes, SharedMemoryLayout.Control) == 1;
            var live = 0;
            using (var probe = new DatabaseFileLock(path, true, false))
                for (var slot = 0; slot < header.Processes; slot++)
                    if (probe.Conflicts(SharedRangeLocks.Liveness(slot))) live++;
            return (ready, live);
        }

        protected string[] DocsNow()
        {
            using var db = new LiteDatabase(Connection(0));
            return Docs(db);
        }

    }
}
#endif
