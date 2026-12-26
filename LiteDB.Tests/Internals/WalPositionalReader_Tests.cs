#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Runtime.InteropServices;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Internals
{
    public class WalPositionalReader_Tests
    {
        [Fact]
        public void Positional_reads_on_the_overlapped_writer_handle_return_the_written_bytes_and_stop_at_the_end()
        {
            // WalFileStream exists for overlapped Windows WAL handles only.
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
            using var file = new TempFile();
            var bytes = new byte[3 * WalChecksum.FrameSize + 100];
            new Random(3145).NextBytes(bytes);
            using var stream = new WalFileStream(file.Filename, FileMode.Create, FileAccess.ReadWrite, FileShare.Read,
                Constants.PAGE_SIZE, FileOptions.None);
            stream.IsAsync.Should().BeTrue();
            stream.IsPlainFile().Should().BeTrue();
            stream.Write(bytes, 0, bytes.Length);
            stream.Position.Should().Be(bytes.Length);
            stream.Length.Should().Be(bytes.Length);
            var frame = new byte[WalChecksum.FrameSize];
            foreach (var position in new long[] { 0, WalChecksum.FrameSize, 2 * WalChecksum.FrameSize, 17 })
            {
                stream.Position = position;
                stream.ReadRequired(frame, 0, frame.Length);
                frame.AsSpan().SequenceEqual(bytes.AsSpan((int)position, frame.Length)).Should().BeTrue();
                stream.Position.Should().Be(position + frame.Length);
            }
            stream.Position = bytes.Length - 40;
            stream.ReadFully(frame, 0, frame.Length).Should().Be(40, "a read stops at the end of the file");
            frame.AsSpan(0, 40).SequenceEqual(bytes.AsSpan(bytes.Length - 40)).Should().BeTrue();
            stream.Read(frame, 0, frame.Length).Should().Be(0);
            stream.ReadByte().Should().Be(-1);
            stream.Position = bytes.Length + 4096;
            stream.Read(frame, 0, 10).Should().Be(0, "past the end of file");
            stream.Position = 5;
            stream.WriteByte(42);
            stream.Position = 5;
            stream.ReadByte().Should().Be(42);
            stream.Position.Should().Be(6);
        }
    }
}
#endif
