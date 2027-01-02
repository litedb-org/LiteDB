using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Internals
{
    public class AesLifecycle_Tests
    {
        [Fact]
        public void Constructor_LengthFailure_ClosesOwnedStream()
        {
            var stream = new TrackingStream { FailLength = true };
            Action create = () => new AesStream("password", stream);
            create.Should().Throw<IOException>().WithMessage("length failed");
            stream.DisposeCount.Should().Be(1);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Dispose_ReleasesCryptoStreams_EvenWhenBaseDisposalFails(bool fail)
        {
            var stream = new TrackingStream();
            var encrypted = new AesStream("password", stream);
            var reader = GetCryptoStream(encrypted, "_reader");
            var writer = GetCryptoStream(encrypted, "_writer");
            stream.FailDispose = fail;
            Action dispose = () => encrypted.Dispose();
            if (fail) dispose.Should().Throw<AggregateException>();
            else dispose.Should().NotThrow();

            reader.CanRead.Should().BeFalse();
            writer.CanWrite.Should().BeFalse();
            encrypted.Dispose();
            stream.DisposeCount.Should().Be(1);
        }

        /// <summary>A close beside a read of another thread: the crypto stream fails with an error of its buffers.</summary>
        [Fact]
        public void A_read_of_a_stream_that_is_closed_meanwhile_says_so()
        {
            var stream = new TrackingStream();
            var encrypted = new AesStream("password", stream);
            encrypted.Write(new byte[8192], 0, 8192);
            encrypted.Position = 0;
            stream.BeforeRead = () => { stream.BeforeRead = null; encrypted.Dispose(); };
            Action read = () => encrypted.Read(new byte[8192], 0, 8192);
            read.Should().Throw<ObjectDisposedException>();
        }

        /// <summary>The same close between two reads of the file: a closed crypto stream can return nothing, as at the end of a file that was cut off.</summary>
        [Theory]
        [InlineData(false)] // the position of a closed file fails, with NotSupportedException
        [InlineData(true)]  // the position was read before the close
        public void A_read_that_ends_early_because_of_a_close_says_so(bool position)
        {
            var stream = new TrackingStream();
            var encrypted = new AesStream("password", stream);
            encrypted.Write(new byte[8192], 0, 8192);
            encrypted.Position = 0;
            encrypted.Dispose();
            stream.ClosedPosition = () => position ? 8192 : throw new NotSupportedException();
            Action read = () => encrypted.Read(new byte[8192], 0, 8192);
            read.Should().Throw<ObjectDisposedException>();
        }

        private static CryptoStream GetCryptoStream(AesStream stream, string field)
        {
            return (CryptoStream)typeof(AesStream).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(stream);
        }

        private sealed class TrackingStream : MemoryStream
        {
            public int DisposeCount { get; private set; }
            public bool FailDispose { get; set; }
            public bool FailLength { get; set; }
            public Action BeforeRead { get; set; }
            public Func<long> ClosedPosition { get; set; }
            public override long Position { get => this.ClosedPosition?.Invoke() ?? base.Position; set => base.Position = value; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                var read = base.Read(buffer, offset, count);
                this.BeforeRead?.Invoke();
                return read;
            }
#if NETCOREAPP
            public override int Read(Span<byte> buffer)
            {
                var read = base.Read(buffer);
                this.BeforeRead?.Invoke();
                return read;
            }
#endif
            public override long Length => this.FailLength ? throw new IOException("length failed") : base.Length;
            protected override void Dispose(bool disposing)
            {
                if (disposing) this.DisposeCount++;
                base.Dispose(disposing);
                if (this.FailDispose) throw new IOException("dispose failed");
            }
        }
    }
}
