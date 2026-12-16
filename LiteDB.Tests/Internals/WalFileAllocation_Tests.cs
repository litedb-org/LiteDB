using System;
using System.IO;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Internals
{
    public class WalFileAllocation_Tests
    {
        [Fact]
        public void Reserving_extents_preserves_length_bytes_and_truncation()
        {
            using var temporary = new TempFile();
            var first = new byte[] { 4, 8, 15, 16, 23, 42 };
            var last = new byte[] { 99, 17, 6 };
            using (var stream = new FileStream(temporary.Filename, FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
            {
                var allocation = new WalFileAllocation();
                stream.Write(first, 0, first.Length);
                stream.Flush();
                allocation.Reserve(stream, WalFileAllocation.ChunkSize * 2L);
                stream.Length.Should().Be(first.Length, "reserved capacity is never a logical WAL tail");
                stream.Position = 0;
                var actual = new byte[first.Length];
                stream.ReadRequired(actual, 0, actual.Length);
                actual.Should().Equal(first);
                stream.SetLength(0);
                allocation.Reset();
                allocation.Reserve(stream, WalFileAllocation.ChunkSize + 1L);
                stream.Length.Should().Be(0);
                stream.Write(last, 0, last.Length);
                stream.Flush(true);
            }
            File.ReadAllBytes(temporary.Filename).Should().Equal(last);
        }

        [Fact]
        public void Reserving_below_the_end_of_file_never_shortens_it()
        {
            // Windows FileAllocationInfo truncates when asked for less than EOF; a reused
            // low slot after Reset must never request that (KEEP_SIZE never truncates).
            using var temporary = new TempFile();
            var length = WalFileAllocation.ChunkSize * 2L + 12345;
            var bytes = new byte[length];
            new Random(3145).NextBytes(bytes);
            using (var stream = new FileStream(temporary.Filename, FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
            {
                var allocation = new WalFileAllocation();
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
                allocation.Reset();
                allocation.Reserve(stream, 8256);
                allocation.Reserve(stream, WalFileAllocation.ChunkSize + 1L);
                stream.Length.Should().Be(length);
                allocation.Reserve(stream, length + WalFileAllocation.ChunkSize);
                stream.Length.Should().Be(length, "reserved capacity is never a logical WAL tail");
                stream.Flush(true);
            }
            File.ReadAllBytes(temporary.Filename).Should().Equal(bytes);
        }

        [Fact]
        public void Starting_writeback_changes_no_byte_length_or_position()
        {
            using var temporary = new TempFile();
            var chunk = new byte[1024 * 1024];
            new Random(3146).NextBytes(chunk);
            var hint = new WritebackHint();
            using (var stream = new FileStream(temporary.Filename, FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
            {
                for (var i = 0; i < 9; i++)
                {
                    stream.Write(chunk, 0, chunk.Length);
                    hint.Written(stream, chunk.Length);
                    stream.Position.Should().Be((i + 1L) * chunk.Length);
                }
                stream.Length.Should().Be(9L * chunk.Length);
                stream.Flush(true);
            }
            var bytes = File.ReadAllBytes(temporary.Filename);
            bytes.Length.Should().Be(9 * chunk.Length);
            for (var i = 0; i < 9; i++) bytes.AsSpan(i * chunk.Length, chunk.Length).SequenceEqual(chunk).Should().BeTrue();

            using var memory = new MemoryStream();
            memory.Write(chunk, 0, chunk.Length);
            hint.Written(memory, WritebackHint.Interval);
            memory.Length.Should().Be(chunk.Length, "caller streams are never touched");
        }

        [Fact]
        public void Caller_streams_keep_their_existing_length_and_write_contract()
        {
            using var stream = new MemoryStream(new byte[] { 1, 2, 3 });
            var allocation = new WalFileAllocation();
            allocation.Reserve(stream, WalFileAllocation.ChunkSize);
            stream.ToArray().Should().Equal(1, 2, 3);
            stream.Length.Should().Be(3);
        }
    }
}
