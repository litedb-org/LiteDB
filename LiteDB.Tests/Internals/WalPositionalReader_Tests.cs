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
            // WalFileWrite exists for overlapped Windows WAL handles only.
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
            using var file = new TempFile();
            var bytes = new byte[3 * WalChecksum.FrameSize + 100];
            new Random(3145).NextBytes(bytes);
            using var stream = new FileStream(file.Filename, FileMode.Create, FileAccess.ReadWrite, FileShare.Read,
                Constants.PAGE_SIZE, FileOptions.Asynchronous);
            var writer = new WalFileWrite(stream);
            try
            {
                writer.Write(bytes, 0, bytes.Length);
                var reader = new WalPositionalReader(writer, stream.Length);
                reader.Length.Should().Be(bytes.Length);
                var frame = new byte[WalChecksum.FrameSize];
                foreach (var position in new long[] { 0, WalChecksum.FrameSize, 2 * WalChecksum.FrameSize, 17 })
                {
                    reader.Position = position;
                    reader.ReadRequired(frame, 0, frame.Length);
                    frame.AsSpan().SequenceEqual(bytes.AsSpan((int)position, frame.Length)).Should().BeTrue();
                    reader.Position.Should().Be(position + frame.Length);
                }
                reader.Position = bytes.Length - 40;
                reader.ReadFully(frame, 0, frame.Length).Should().Be(40, "a read stops at the end of the file");
                frame.AsSpan(0, 40).SequenceEqual(bytes.AsSpan(bytes.Length - 40)).Should().BeTrue();
                reader.Read(frame, 0, frame.Length).Should().Be(0);
                writer.Read(frame, 0, 10, bytes.Length + 4096).Should().Be(0, "past the end of file");
                stream.Position.Should().Be(bytes.Length, "reads never move the writer");
            }
            finally { writer.Dispose(); }
        }
    }
}
#endif
