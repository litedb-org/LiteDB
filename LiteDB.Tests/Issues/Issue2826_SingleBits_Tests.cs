using System;
using System.Linq;
using System.Text;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// One changed bit that older versions did not notice, and healthy content that looks damaged
    /// </summary>
    public class Issue2826_SingleBits_Tests
    {
        private static BsonDocument[] Docs(int count, int size) =>
            Enumerable.Range(1, count).Select(i => new BsonDocument { ["_id"] = i, ["own"] = i, ["data"] = new byte[size] }).ToArray();

        /// <summary>
        /// Each document has its own page, so only the damaged link leads there. Old versions ignored the upper bits of a page number.
        /// </summary>
        [Fact]
        public void Upper_bit_of_a_link_to_a_single_document_loses_nothing()
        {
            for (var bit = 20; bit < 32; bit++)
            {
                var builder = new V7Builder();
                var rows = builder.Add("rows", Docs(3, 2500));
                builder.Build();
                builder.Set(rows[1].NodePage, rows[1].LinkOffset, rows[1].Page ^ (1u << bit));

                var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

                result.Ids("rows").Should().Equal(new[] { 1, 2, 3 }, "bit {0}", bit);
                result.Messages().Should().ContainSingle().Which.Should().Contain("leads behind the end of the file");
            }
        }

        /// <summary>
        /// The link without its upper bits leads to the document of another entry, so the key decides
        /// </summary>
        [Fact]
        public void Upper_bit_of_a_wrong_link_gives_no_other_document()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Docs(3, 2500));
            builder.Build();
            builder.Set(rows[1].NodePage, rows[1].LinkOffset, rows[2].Page ^ (1u << 28));

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 3);
            result["rows"].Should().OnlyContain(x => x["_id"] == x["own"]);
            result.Messages().Should().Contain(x => x.Contains("(_id 2)"));
        }

        /// <summary>
        /// The password is still right, but all pages are decrypted with a wrong key
        /// </summary>
        [Fact]
        public void Damaged_salt_gives_no_empty_database()
        {
            var image = new V7Image(true);

            for (var i = 0; i < 16; i += 5)
            {
                var bytes = image.ToArray();
                bytes[85 + i] ^= 1;

                Action upgrade = () => Issue2826_Fixture.UpgradeAny(bytes, image.Password);

                upgrade.Should().Throw<LiteException>().WithMessage("*salt*");
            }
        }

        /// <summary>
        /// All pages moved by one place. Their own numbers show that they were decrypted with the right key.
        /// </summary>
        [Fact]
        public void Encrypted_file_whose_pages_moved_is_read()
        {
            var image = new V7Image(true);
            var bytes = image.ToArray().ToList();
            bytes.InsertRange(2 * V7Image.PageSize, new byte[V7Image.PageSize]);

            Issue2826_Fixture.Upgrade(image, bytes: bytes.ToArray()).Lost.Should().BeEmpty();
        }

        [Theory]
        [InlineData("$.own - 1.", true)]
        [InlineData("$.name + 'x\\'.'", true)]
        [InlineData("$.name + '\\'.('", true)]
        [InlineData("$.name + '.'", true)]
        [InlineData("$.[\"2020\"]", true)]
        [InlineData("JOIN([\"\"],\"\")+$.name", true)]
        [InlineData("$.2020", false)]
        [InlineData("$.$", false)]
        [InlineData("$.-", false)]
        [InlineData("$. ", false)]
        [InlineData("$.person.1", false)]
        [InlineData("$.person.$", false)]
        [InlineData("STRING($.!)", false)]
        [InlineData("STRING($.2020)", false)]
        [InlineData("$.name+$.8", false)]
        [InlineData("$.name+$.#.b", false)]
        [InlineData("$.!.b", false)]
        [InlineData("$.items[@.8=1].name", false)]
        [InlineData("$.own * 1.5 + 2.", true)]
        [InlineData("$.items[*].name", true)]
        [InlineData("$.a1.b", true)]
        [InlineData("$.$x", true)]
        [InlineData("UPPER($.$x)", true)]
        [InlineData("UPPER($.$)", false)]
        [InlineData("$.[\"a.\"] + '.8'", true)]
        public void Index_is_refused_only_if_a_name_is_lost(string expression, bool isValid)
        {
            new IndexCheckV7().TryCheck("x", new CollectionIndexV7 { Slot = 1, Name = "x", Expression = expression }, out var error).Should().Be(isValid, error);

            if (isValid == false) error.Should().Contain("has a field whose name is not valid here");
        }

        /// <summary>
        /// v4 keeps two fields whose names differ only in case, and the document that is read here has one of them
        /// </summary>
        [Fact]
        public void Length_of_a_document_with_similar_names_is_repaired()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Enumerable.Range(1, 5).Select(i => new V7Builder.Entry { Key = i, Document = SimilarNames(i) }).ToArray());
            builder.Build();
            var position = rows[1].BlockOffset + 8;
            builder.Set(rows[1].Page, position, BitConverter.ToUInt32(builder[rows[1].Page], position) ^ 4);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(1, 2, 3, 4, 5);
            result.Messages().Should().Contain(x => x.StartsWith($"Page {rows[1].Page} was repaired"));
        }

        /// <summary>
        /// A date of the document and one of the index can be equal and have different kinds
        /// </summary>
        [Fact]
        public void Equal_dates_have_the_same_hash()
        {
            foreach (var date in new[] { DateTime.MinValue, DateTime.MaxValue })
            {
                var left = new BsonValue(DateTime.SpecifyKind(date, DateTimeKind.Utc));
                var right = new BsonValue(DateTime.SpecifyKind(date, DateTimeKind.Unspecified));

                IdComparerV7.Instance.Equals(left, right).Should().BeTrue();
                IdComparerV7.Instance.GetHashCode(left).Should().Be(IdComparerV7.Instance.GetHashCode(right));
            }
        }

        private static byte[] SimilarNames(int id)
        {
            var bytes = BsonSerializer.Serialize(new BsonDocument { ["_id"] = id, ["xa"] = 1, ["xb"] = 2, ["data"] = new byte[300] });
            var position = Enumerable.Range(0, bytes.Length - 1).First(x => bytes[x] == 'x' && bytes[x + 1] == 'b');

            Encoding.ASCII.GetBytes("Xa").CopyTo(bytes, position);

            return bytes;
        }
    }
}
