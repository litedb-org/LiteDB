using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// A key compared in its page must give exactly the result of decoding it and calling BsonValue.CompareTo.
    /// </summary>
    public class IndexKeyOrder_Tests
    {
        public static IEnumerable<object[]> Collations() => new[]
        {
            "", "en-US/None", "en-US/IgnoreCase", "en-US/IgnoreSymbols", "en-US/StringSort", "en-US/Ordinal",
            "en-US/OrdinalIgnoreCase", "de-DE/IgnoreNonSpace", "de-DE/IgnoreCase, IgnoreNonSpace", "sv-SE/None",
            "tr-TR/IgnoreCase", "da-DK/None", "ja-JP/IgnoreKanaType, IgnoreWidth"
        }.Select(x => new object[] { x });

        private static Collation Create(string collation) => collation == "" ? Collation.Binary : new Collation(collation);

        private static readonly BsonValue[] Numbers =
        {
            0, 1, -1, 7, int.MinValue, int.MaxValue,
            0L, 1L, -1L, 7L, (long)int.MaxValue, int.MaxValue + 1L, long.MinValue, long.MaxValue, 9007199254740992L, 9007199254740993L, -9007199254740993L,
            0d, -0d, 1d, 0.1d, 7d, 7.5d, -7.5d, double.NaN, double.PositiveInfinity, double.NegativeInfinity, double.Epsilon, -double.Epsilon,
            double.MinValue, double.MaxValue, 9007199254740992d, 9007199254740994d, 9223372036854775807d,
            0m, 1m, 0.1m, 7m, 7.0m, 7.5m, decimal.MinValue, decimal.MaxValue, 9007199254740993m, new decimal(1, 0, 0, true, 28)
        };

        private static readonly BsonValue[] Strings = new[]
        {
            "", " ", "a", "A", "b", "B", "ab", "Ab", "a b", "a-b", "co-op", "coop", "CO-OP", "\0", "a\0", "a\0b", "\u200d", "\u00ad", "a\u00adb",
            "\u00e4", "a\u0308", "\u00c4", "ae", "\u00e6", "z", "\u00e5", "aa", "Aa", "ss", "\u00df", "SS", "i", "I", "\u0131", "\u0130", "i\u0307",
            "\u30ab", "\uff76", "\u304b", "\uff41", "1", "10", "2", "\ue000", "\uffff", "\ufffd", "\ud83d\ude00", "\ud801\udc00", "\ud801\udc28",
            "\ufb01", "fi", new string('a', 1023), new string('a', 1022) + "b", new string('\u20ac', 341), new string('\u20ac', 340) + "abc"
        }.Select(x => new BsonValue(x)).ToArray();

        private static readonly BsonValue[] Others =
        {
            BsonValue.Null, false, true,
            new byte[0], new byte[] { 0 }, new byte[] { 1 }, new byte[] { 1, 2 }, new byte[] { 255 }, new byte[1023],
            ObjectId.Empty, new ObjectId("0102030405060708090a0b0c"), new ObjectId("0102030405060708090a0b0d"), new ObjectId("0102030405060908090a0b0c"),
            new ObjectId("010203040506ff08090a0b0c"), new ObjectId("ff02030405060708090a0b0c"), new ObjectId("7f02030405060708090a0b0c"),
            new ObjectId("010203ff05060708090a0b0c"), new ObjectId("01020304ff060708090a0b0c"), new ObjectId("ffffffffffffffffffffffff"),
            Guid.Empty, new Guid("01020304-0506-0708-090a-0b0c0d0e0f10"), new Guid("01020304-0506-0708-090a-0b0c0d0e0f11"), new Guid("04030201-0506-0708-090a-0b0c0d0e0f10"),
            new Guid("01020304-0605-0708-090a-0b0c0d0e0f10"), new Guid("01020304-0506-ff08-090a-0b0c0d0e0f10"), new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff"),
            DateTime.MinValue, DateTime.MaxValue, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Local),
            new DateTime(2020, 7, 1, 1, 2, 3, 4, DateTimeKind.Unspecified),
            new BsonDocument(), new BsonDocument { ["a"] = 1 }, new BsonDocument { ["a"] = "A" }, new BsonDocument { ["a"] = "a" }, new BsonDocument { ["b"] = 1L },
            new BsonArray(), new BsonArray { 1, "a" }, new BsonArray { 1d, "A" }, new BsonArray { new BsonArray() }
        };

        // Values a caller can search for, but that are not stored like this (or at all).
        private static readonly BsonValue[] SearchOnly =
        {
            BsonValue.MinValue, BsonValue.MaxValue, "\ud800", "x\udc00y", new BsonVector(new[] { 1f, 2f }),
            new ObjectId(0x01020304, -1, -1, -1), new ObjectId(0x01020304, 0x7f050607, 0x0809, 0x7f0a0b0c), new ObjectId(-1, int.MinValue, 0, int.MaxValue),
            new BsonValue((object)uint.MaxValue), new BsonValue((object)ulong.MaxValue)
        };

        private static BsonValue[] Stored => Numbers.Concat(Strings).Concat(Others).ToArray();

        [Theory]
        [MemberData(nameof(Collations))]
        public void Key_compared_in_its_page_orders_like_the_decoded_key(string name)
        {
            var collation = Create(name);
            var stored = Stored;
            var searched = stored.Concat(SearchOnly).ToArray();
            var pages = new KeyPages();
            var nodes = stored.Select(pages.Add).ToList();
            nodes.Add(pages.Add(BsonValue.MinValue));
            nodes.Add(pages.Add(BsonValue.MaxValue));

            foreach (var node in nodes)
            {
                // Decoding does not share code with the comparison in the page.
                var key = node.Page.GetIndexNode(node.Position.Index).Key;

                key.Type.Should().Be(node.Key.Type);

                foreach (var value in searched)
                {
                    Compare(node.Cursor, value, collation).Should().Be(key.CompareTo(value, collation), "stored {0}: {1}, searched {2}: {3}, {4}",
                        key.Type, key, value.Type, value, name);
                }
            }

            stored.Select(x => x.Type).Distinct().Should().HaveCount(13, "every type an index can store must be compared");
        }

        [Fact]
        public void Every_pair_of_stored_and_searched_types_has_the_documented_sign()
        {
            // Oracle without any LiteDB comparison: the exact order of each value, or of its type.
            var ordered = new BsonValue[]
            {
                BsonValue.MinValue, BsonValue.Null, double.NaN, double.NegativeInfinity, decimal.MinValue, long.MinValue, int.MinValue, -1.5d, -1, 0L, double.Epsilon,
                0.1m, 1, 9007199254740992d, 9007199254740993L, long.MaxValue, decimal.MaxValue, 1e30d, double.PositiveInfinity,
                "", "A", "B", "a", "\ud83d\ude00", new BsonDocument(), new BsonArray(), new byte[] { 1 },
                new ObjectId("7f0000000000000000000000"), new ObjectId("800000000000000000000000"), new ObjectId("800000000000800000000000"), new ObjectId("800000010000000000000000"),
                Guid.Empty, new Guid("00000001-0000-0000-0000-000000000000"), new Guid("80000000-0000-0000-0000-000000000000"),
                false, true, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc), new BsonVector(new[] { 1f }), new BsonVector(new[] { 2f }), BsonValue.MaxValue
            };
            var pages = new KeyPages();
            var nodes = ordered.Select(pages.Add).ToArray();

            for (var left = 0; left < ordered.Length; left++)
            {
                for (var right = 0; right < ordered.Length; right++)
                {
                    nodes[left].Cursor.CompareKey(ordered[right], Collation.Binary).Should().Be(Math.Sign(left - right), "{0} against {1}", ordered[left], ordered[right]);
                }
            }
        }

        [Theory]
        [MemberData(nameof(Collations))]
        public void Random_stored_bytes_order_like_the_decoded_key(string name)
        {
            var collation = Create(name);
            var random = new Random(3131);
            var types = new[] { BsonType.Int32, BsonType.Int64, BsonType.Double, BsonType.Guid, BsonType.ObjectId, BsonType.String, BsonType.Boolean, BsonType.DateTime };
            var pages = new KeyPages();
            var node = pages.Add(new byte[1000]);
            var start = node.Page.Buffer.ReadUInt16(BasePage.CalcPositionAddr(node.Position.Index)) + IndexNode.KeyOffset(node.Levels);
            var decoded = new List<BsonValue>();
            var invalidText = 0;

            for (var i = 0; i < 6000; i++)
            {
                var type = types[i % types.Length];
                var bytes = new byte[type == BsonType.String ? random.Next(0, 24) : 16];

                random.NextBytes(bytes);
                // short alphabets reach equal prefixes, combining marks and broken sequences more often
                if (type == BsonType.String && i % 3 != 0) bytes = bytes.Select(x => new byte[] { 0x61, 0x41, 0x2d, 0xcc, 0x88, 0xc3, 0xa4, 0 }[x % 8]).ToArray();
                if (i % 5 == 0 && decoded.Count > 0 && type != BsonType.String) Array.Clear(bytes, 0, random.Next(16));

                node.Page.Buffer.Write((byte)type, start);
                if (type == BsonType.String) node.Page.Buffer.Write((byte)bytes.Length, start + 1);
                node.Page.Buffer.Write(bytes, start + (type == BsonType.String ? 2 : 1));

                if (type == BsonType.String && !IsValidText(bytes))
                {
                    invalidText++;
                    Refused(() => node.Page.GetIndexNode(node.Position.Index).Key);
                    Refused(() => Compare(node.Cursor, "a", collation));
                    continue;
                }

                var key = node.Page.GetIndexNode(node.Position.Index).Key;
                key.Type.Should().Be(type);
                decoded.Add(key);

                foreach (var value in new[] { key, decoded[random.Next(decoded.Count)], decoded[Math.Max(0, decoded.Count - 1 - types.Length)], Numbers[random.Next(Numbers.Length)], Strings[random.Next(Strings.Length)] })
                {
                    Compare(node.Cursor, value, collation).Should().Be(key.CompareTo(value, collation), "{0} {1} against {2} {3}, {4}", key.Type, key, value.Type, value, name);
                }
            }

            invalidText.Should().BeGreaterThan(50, "stored text can be invalid UTF-8");
        }

        private static bool IsValidText(byte[] bytes)
        {
            try { new System.Text.UTF8Encoding(false, true).GetCharCount(bytes); }
            catch (ArgumentException) { return false; }
            return true;
        }

        private static void Refused(Func<object> read) =>
            read.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_DATAFILE_STATE);

        [Fact]
        public void Longest_text_keys_order_like_the_decoded_key()
        {
            var pages = new KeyPages();
            var values = new[] { new string('\ud83d', 0), new string('x', 1023), new string('x', 1022) + "y", new string('\u00e4', 511), new string('\uffff', 341), string.Concat(Enumerable.Repeat("\ud83d\ude00", 255)) };

            foreach (var stored in values)
            {
                var cursor = pages.Add(stored).Cursor;
                foreach (var value in values)
                {
                    cursor.CompareKey(value, Collation.Binary).Should().Be(Math.Sign(string.CompareOrdinal(stored, value)));
                }
            }

            // 1023 bytes that are no text
            var node = pages.Add(new byte[1023]);
            KeyPages.WriteKey(node, BsonType.String, Enumerable.Repeat((byte)0xff, 1023).ToArray());
            Refused(() => node.Cursor.CompareKey(new string('\ufffd', 1023), Collation.Binary));
        }

        private static int Compare(IndexNodeCursor cursor, BsonValue value, Collation collation) => cursor.CompareKey(value, collation);

        private sealed class KeyPages
        {
            private IndexPage _page;
            private uint _pageID;

            internal IndexNode Add(BsonValue key)
            {
                var length = IndexNode.GetNodeLength(3, key, out var keyLength);

                if (_page == null || _page.FreeBytes < length + 100)
                {
                    var buffer = new PageBuffer(new byte[8192], 0, 1) { ShareCounter = Constants.BUFFER_WRITABLE };
                    GC.SuppressFinalize(buffer);
                    _page = new IndexPage(buffer, ++_pageID);
                }

                if (keyLength <= Constants.MAX_INDEX_KEY_LENGTH) return _page.InsertIndexNode(0, 3, key, PageAddress.Empty, length);

                // A stored length can name two bytes more than the engine accepts for a key, and a debug build refuses
                // to write such a key. Reserve its space with a short one and store its bytes over that.
                var node = _page.InsertIndexNode(0, 3, key.IsString ? new BsonValue("") : new BsonValue(new byte[0]), PageAddress.Empty, length);
                WriteKey(node, key.Type, key.IsString ? Encoding.UTF8.GetBytes(key.AsString) : key.AsBinary);
                return node;
            }

            internal static void WriteKey(IndexNode node, BsonType type, byte[] bytes)
            {
                var start = node.Page.Buffer.ReadUInt16(BasePage.CalcPositionAddr(node.Position.Index)) + IndexNode.KeyOffset(node.Levels);

                ExtendedLengthHelper.WriteLength(type, (ushort)bytes.Length, out var typeByte, out var lengthByte);
                node.Page.Buffer.Write(new[] { typeByte, lengthByte }.Concat(bytes).ToArray(), start);
            }
        }
    }
}
