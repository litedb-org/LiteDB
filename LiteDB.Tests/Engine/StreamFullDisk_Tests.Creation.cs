using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Engine
{
    public partial class StreamFullDisk_Tests
    {
        /// <summary>The stream was empty, and part of a first page is no database.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_creation_refused_by_a_full_disk_leaves_an_empty_stream(bool encrypted)
        {
            var password = encrypted ? Password : null;
            var needed = encrypted ? 4 : 2; // half pages: the header, and the salt before it
            for (var blocks = 0; blocks < needed; blocks++)
            {
                using var storage = new LimitedStream(Array.Empty<byte>()) { Space = blocks * Step };
                Record.Exception(() => Open(storage, password)).Should().BeAssignableTo<IOException>();
                storage.Length.Should().Be(0);
                Reopened(storage, storage, "another password").Should().BeEmpty();
            }
        }

        /// <summary>A creation that ended after part of its salt page can be resumed, also after a full disk.</summary>
        [Theory]
        [InlineData(17)]
        [InlineData(64)]
        [InlineData(PAGE_SIZE)]
        public void A_resumed_creation_refused_by_a_full_disk_can_be_repeated(int length)
        {
            using var created = new LimitedStream(Array.Empty<byte>());
            Open(created, Password).Dispose();
            var part = created.ToArray().Take(length).ToArray();
            for (var blocks = 1; blocks < 4; blocks++)
            {
                using var storage = new LimitedStream(part) { Space = blocks * Step };
                Record.Exception(() => Open(storage, Password)).Should().BeAssignableTo<IOException>();
                storage.Length.Should().Be(length);
                Reopened(storage, storage, Password).Should().BeEmpty();
            }
        }

        [Fact]
        public void An_encrypted_creation_that_ends_after_any_write_can_be_resumed()
        {
            using var storage = new SnapshotStream();
            Open(storage, Password).Dispose();
            storage.AfterWrites.Count.Should().BeGreaterThan(3);
            foreach (var bytes in storage.AfterWrites)
            {
                using var stream = new LimitedStream(bytes);
                Reopened(stream, stream, Password).Should().BeEmpty("the creation ended after {0} bytes", bytes.Length);
            }
        }

        private sealed class SnapshotStream : MemoryStream
        {
            internal readonly List<byte[]> AfterWrites = new List<byte[]>();

            public override void Write(byte[] buffer, int offset, int count)
            {
                base.Write(buffer, offset, count);
                AfterWrites.Add(this.ToArray());
            }

            public override void WriteByte(byte value) => this.Write(new[] { value }, 0, 1);
        }

        /// <summary>With a password, a file of one page counts as one that has only its salt so far.</summary>
        [Fact]
        public void A_wrong_open_of_a_new_database_changes_nothing()
        {
            using var stream = new LimitedStream(Array.Empty<byte>());
            Open(stream, null).Dispose();
            var original = stream.ToArray();
            original.Length.Should().Be(PAGE_SIZE);
            Record.Exception(() => Open(stream, Password)).Should().BeOfType<LiteException>();
            stream.ToArray().Should().Equal(original);
        }

        [Fact]
        public void An_empty_file_stream_without_write_access_is_refused_as_before()
        {
            using var file = new TempFile();
            File.WriteAllBytes(file.Filename, Array.Empty<byte>());
            using var stream = new FileStream(file.Filename, FileMode.Open, FileAccess.Read);
            Record.Exception(() => new LiteDatabase(stream)).Should().BeOfType<NotSupportedException>();
        }

        [Fact]
        public void A_creation_with_refused_settings_leaves_an_empty_stream()
        {
            using var stream = new MemoryStream();
            Record.Exception(() => new LiteEngine(new EngineSettings { DataStream = stream, Password = Password, InitialSize = 10 * PAGE_SIZE }))
                .Should().BeOfType<LiteException>();
            stream.Length.Should().Be(0);
        }
    }
}
