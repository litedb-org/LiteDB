using System;
using System.IO;
using System.Threading.Tasks;
using FluentAssertions;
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
