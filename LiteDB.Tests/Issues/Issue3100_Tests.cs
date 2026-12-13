using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    [Collection(nameof(SharedPeerCallbackCollection))]
    public class Issue3100_Tests
    {
        [Fact]
        public void Peer_call_from_FileStorage_Upload_source_stream_is_refused_instead_of_hanging()
        {
            using var file = new TempFile();
            var cs = new ConnectionString { Filename = file.Filename, Connection = ConnectionType.Shared };

            using var outer = new LiteDatabase(cs);
            using var peer = new LiteDatabase(cs);
            peer.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });

            Exception refusal = null;
            using var source = new PeerCallingStream(() =>
            {
                try
                {
                    peer.GetCollection("rows").Count();
                }
                catch (Exception ex)
                {
                    refusal = ex;
                    throw;
                }
            });

            var upload = Task.Run(() => outer.FileStorage.Upload("f1", "f1.bin", source));
            var completed = Task.WaitAny(new Task[] { upload }, TimeSpan.FromSeconds(5)) == 0;

            if (!completed)
            {
                // Unblock the hanging peer call on teardown so TempFile cleanup succeeds.
                outer.Dispose();
                Task.WaitAny(new Task[] { upload }, TimeSpan.FromSeconds(5));
            }

            completed.Should().BeTrue("a peer call from FileStorage.Upload's source stream must be refused instead of deadlocking");
            refusal.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("another connection");

            // Neither connection is poisoned after the refusal.
            peer.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
            outer.FileStorage.Upload("f2", "f2.bin", new MemoryStream(new byte[] { 1, 2, 3 }));
        }

        [Fact]
        public void Peer_call_from_FileStorage_Upload_source_stream_is_refused_when_a_write_pinned_the_thread_first()
        {
            // The pin owner, its leased reader, and the upload must share one thread, so the
            // scenario runs on a worker bounded by a join instead of the test thread.
            var done = new ManualResetEventSlim(false);
            Exception failure = null;

            var worker = new Thread(() =>
            {
                try
                {
                    using var file = new TempFile();
                    var engine = new SharedEngine(new EngineSettings
                    {
                        Filename = file.Filename,
                        // An identity transform forces the leased-reader path: a null one lets a
                        // small result buffer instead, and then no reader pins the next write.
                        ReadTransform = (_, value) => value,
                    })
                    {
                        // The pin must outlive the write that started it, or Upload would find no pin and take the owner route.
                        PinIdleLimit = TimeSpan.FromMinutes(10),
                        PinHoldLimit = TimeSpan.FromMinutes(10),
                    };
                    using var outer = new LiteDatabase(engine);
                    using var peer = new LiteDatabase(new SharedEngine(new EngineSettings { Filename = file.Filename }));
                    outer.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });

                    // A leased reader plus a same-thread write pin the engine for this thread. Upload's
                    // transaction then only holds the pin between its engine calls, which the ownership
                    // frame must still recognize while the source stream runs.
                    using var anchor = engine.Query("rows", new Query());
                    anchor.Read().Should().BeTrue();
                    outer.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
                    engine.Pin.Should().NotBeNull("a write of a thread with a leased reader pins");

                    Exception refusal = null;
                    using var source = new PeerCallingStream(() =>
                    {
                        try
                        {
                            peer.GetCollection("rows").Count();
                        }
                        catch (Exception ex)
                        {
                            refusal = ex;
                            throw;
                        }
                    });

                    try
                    {
                        outer.FileStorage.Upload("f1", "f1.bin", source);
                    }
                    catch (InvalidOperationException ex)
                    {
                        refusal.Should().NotBeNull();
                        ex.Message.Should().Contain("another connection");
                    }

                    // Neither connection is poisoned after the refusal, and the rolled-back upload left no chunks.
                    peer.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 3 });
                    outer.GetCollection("_files").Count().Should().Be(0);
                    outer.GetCollection("_chunks").Count().Should().Be(0);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    done.Set();
                }
            }) { IsBackground = true };

            worker.Start();
            done.Wait(TimeSpan.FromSeconds(15)).Should().BeTrue("a peer call from an upload under a pinned transaction must be refused instead of deadlocking");
            failure.Should().BeNull();
        }

        private sealed class PeerCallingStream : Stream
        {
            private readonly Action _onFirstRead;
            private bool _called;

            public PeerCallingStream(Action onFirstRead) => _onFirstRead = onFirstRead;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (!_called)
                {
                    _called = true;
                    _onFirstRead();
                }
                return 0;
            }
        }
    }
}
