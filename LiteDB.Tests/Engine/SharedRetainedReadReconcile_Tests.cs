#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    [Collection(nameof(SharedAbandonedReaderCollection))]
    public class SharedRetainedReadReconcile_Tests
    {
        /// <summary>
        /// One-file: when the owner's own read of its transaction's result stops the core, that
        /// read ends the transaction at once (the retained-read reconcile), which forces the tenure
        /// to end. A peer writes before the owner disposes the result or calls again.
        /// </summary>
        [OneFileFact]
        public void Owner_read_that_stops_the_core_releases_the_tenure_before_the_result_is_disposed()
        {
            using var file = new TempFile();
            SharedAbandonedReader_Tests.Seed(file.Filename);
            Thread stopper = null;
            Func<string, BsonValue, BsonValue> stopping = (_, row) =>
            {
                if (ReferenceEquals(Thread.CurrentThread, Volatile.Read(ref stopper))) throw new IOException("read stopped the core");
                return row;
            };
            var settings = new EngineSettings { Filename = file.Filename, SharedOneFile = true, ReadTransform = stopping };
            var engine = new SharedEngine(settings);
            try
            {
                engine.BeginTrans().Should().BeTrue();
                engine.Insert("other", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
                var reader = engine.Query("docs", new Query());
                reader.Read().Should().BeTrue();
                Volatile.Write(ref stopper, Thread.CurrentThread);
                Record.Exception(() => reader.Read()).Should().BeOfType<IOException>();
                Volatile.Write(ref stopper, null);

                using (var peer = new SharedEngine(settings.Clone()))
                {
                    Exception peerError = null;
                    var write = new Thread(() => peerError = Record.Exception(() =>
                        peer.Insert("peer", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32))) { IsBackground = true };
                    write.Start();
                    write.Join(TimeSpan.FromSeconds(10)).Should().BeTrue("the stopped read ended the transaction and its tenure");
                    peerError.Should().BeNull();
                }
                reader.Dispose();
                Record.Exception(() => engine.Commit()).Should().BeOfType<IOException>();
            }
            finally { engine.Dispose(); }
            using var db = new LiteDatabase(file.Filename);
            db.GetCollection("other").Count().Should().Be(0);
            db.GetCollection("peer").Count().Should().Be(1);
        }
    }
}
#endif
