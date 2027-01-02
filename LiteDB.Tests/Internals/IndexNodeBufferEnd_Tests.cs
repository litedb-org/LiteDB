using System;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Internals
{
    /// <summary>
    /// A damaged node can claim links or key bytes after the end of its segment, which is the end of the bytes that it may
    /// read. It must fail where a full decode (<see cref="IndexWalkModel"/>) fails, and not only when the key is compared.
    /// </summary>
    public class IndexNodeBufferEnd_Tests
    {
        private const int PageStart = PAGE_SIZE; // a page before it, so page offsets differ from array offsets
        private const int SegmentEnd = PAGE_SIZE / 2; // other bytes of the page follow it

        private static readonly Collation _collation = new Collation("en-US/IgnoreCase");

        private static readonly BsonValue[] _values =
        {
            BsonValue.MinValue, 1, 5L, 1.5, 2m, "a", new byte[] { 1 }, ObjectId.Empty, Guid.Empty, true, new DateTime(2020, 1, 1), BsonValue.MaxValue
        };

        /// <summary>
        /// An index page with one node that ends at <see cref="SegmentEnd"/>
        /// </summary>
        private static byte[] PageBytes(int position, byte levels)
        {
            var bytes = new byte[PageStart + PAGE_SIZE];

            bytes[PageStart + BasePage.P_PAGE_TYPE] = (byte)PageType.Index;
            bytes[PageStart + BasePage.P_ITEMS_COUNT] = 1;
            bytes[PageStart + BasePage.P_HIGHEST_INDEX] = 0;
            BitConverter.GetBytes((ushort)position).CopyTo(bytes, PageStart + BasePage.CalcPositionAddr(0));
            BitConverter.GetBytes((ushort)(SegmentEnd - position)).CopyTo(bytes, PageStart + BasePage.CalcLengthAddr(0));
            bytes[PageStart + position + IndexNode.P_LEVELS] = levels;

            return bytes;
        }

        /// <summary>
        /// Compare each way to read the node with a full decode. Returns the outcome of the decode
        /// </summary>
        private static string Check(byte[] bytes, string because)
        {
            var page = new IndexPage(new PageBuffer(bytes, PageStart, 1));
            var address = new PageAddress(page.PageID, 0);

            IndexWalkModel.Node Decode() => new IndexWalkModel.Node(address, page.Get(0));

            var decoded = IndexWalkModel.Outcome(() => Decode().ToString());

            IndexWalkModel.ShouldAgree(IndexWalkModel.Outcome(() => IndexWalkModel.Describe(page.GetIndexNode(0))), decoded, because);

            // a neighbour is checked before it is linked, without a compare
            var valid = IndexWalkModel.Outcome(() => { Decode(); return "valid"; });

            IndexWalkModel.ShouldAgree(IndexWalkModel.Outcome(() => { new IndexNodeCursor(page, 0).CheckKey(); return "valid"; }), valid, because);

            foreach (var value in _values)
            {
                var expected = IndexWalkModel.Outcome(() => Decode().Key.CompareTo(value, _collation).ToString());

                IndexWalkModel.ShouldAgree(IndexWalkModel.Outcome(() => new IndexNodeCursor(page, 0).CompareKey(value, _collation).ToString()),
                    expected, $"{because}, compared with {value.Type}");
            }

            return decoded;
        }

        [Fact]
        public void Links_after_the_end_of_the_buffer_fail_like_a_full_decode()
        {
            // the links of 18 levels end exactly at the end of the segment
            const int position = SegmentEnd - 12 - 18 * 10;

            for (var shift = 0; shift < 10; shift++)
            {
                for (var levels = 0; levels <= byte.MaxValue; levels++)
                {
                    var bytes = PageBytes(position + shift, (byte)levels);
                    Check(bytes, $"position +{shift}, {levels} levels");

                    // the key needs its type byte after the links
                    var page = new IndexPage(new PageBuffer(bytes, PageStart, 1));
                    IndexWalkModel.IsError(IndexWalkModel.Outcome(() => new IndexNodeCursor(page, 0).Levels.ToString()))
                        .Should().Be(levels == 0 || levels >= 18, "position +{0}, {1} levels", shift, levels);
                }
            }
        }

        [Theory]
        [InlineData(4)]
        [InlineData(6)]
        public void Key_after_the_end_of_the_buffer_fails_like_a_full_decode(int available)
        {
            // Every type byte: 6 bits are the type, 2 bits belong to the length of a string or binary key.
            // With 4 bytes available, both are also the segment length in the page footer.
            for (var type = 0; type <= byte.MaxValue; type++)
            {
                foreach (var second in new byte[] { 0, 1, 2, 3, 4, 5, 31 })
                {
                    Check(KeyBytes((BsonType)type, available, second), $"type byte {type}, then {second}");
                }
            }
        }

        [Theory]
        [InlineData(BsonType.Int32, 6, 1)]
        [InlineData(BsonType.Boolean, 4, 1)]
        [InlineData(BsonType.String, 4, 2)] // the last content byte is the last byte of the buffer
        [InlineData(BsonType.String, 6, 4)]
        [InlineData(BsonType.Binary, 6, 4)]
        public void Key_that_ends_inside_the_buffer_is_read(BsonType type, int available, int second)
        {
            IndexWalkModel.IsError(Check(KeyBytes(type, available, second), type.ToString())).Should().BeFalse();
        }

        [Theory]
        [InlineData(BsonType.Int32, 4, 1)] // one byte too long
        [InlineData(BsonType.Int64, 6, 1)]
        [InlineData(BsonType.Double, 6, 1)]
        [InlineData(BsonType.DateTime, 6, 1)]
        [InlineData(BsonType.ObjectId, 6, 1)]
        [InlineData(BsonType.Guid, 6, 1)]
        [InlineData(BsonType.String, 4, 3)] // one byte too long
        [InlineData(BsonType.String, 6, 5)]
        [InlineData(BsonType.Binary, 6, 5)]
        public void Key_that_ends_after_the_buffer_is_reported(BsonType type, int available, int second)
        {
            IndexWalkModel.IsError(Check(KeyBytes(type, available, second), type.ToString())).Should().BeTrue();
        }

        /// <summary>
        /// A key whose type byte has this many bytes up to the end of the buffer. The second byte is content, or the length
        /// of a string or binary key
        /// </summary>
        private static byte[] KeyBytes(BsonType type, int available, int second)
        {
            var keyStart = SegmentEnd - available;
            var bytes = PageBytes(keyStart - IndexNode.KeyOffset(1), 1);

            bytes[PageStart + keyStart] = (byte)type;
            bytes[PageStart + keyStart + 1] = (byte)second;

            return bytes;
        }
    }
}
