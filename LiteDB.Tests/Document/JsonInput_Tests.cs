using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Document
{
    /// <summary>
    /// What v6 reads and refuses as JSON, next to LiteDB 5.0.21 (docs/migration-v6.md): a reader can hold
    /// several values, a string holds one, and a refused text is a LiteException as it was.
    /// </summary>
    [Trait("Category", "RegressionSince5021")]
    public class JsonInput_Tests
    {
        private const string Lines = "{a:1}\n{a:2} -- comment\n[3]";

        [Fact]
        public void JsonReader_reads_several_documents_from_one_reader()
        {
            var reader = new JsonReader(new StringReader(Lines));
            Read(() => reader.Deserialize()).Should().Equal("{\"a\":1}", "{\"a\":2}", "[3]");
        }

        /// <summary>
        /// The next value can still be on its way (a connection), so nothing beyond the value is asked for.
        /// </summary>
        [Fact]
        public void A_value_is_returned_before_the_reader_has_more()
        {
            using var input = new EndlessReader("{a:1}\n");
            JsonSerializer.Deserialize(input).ToString().Should().Be("{\"a\":1}");
            using var second = new EndlessReader("{a:1}\n");
            new JsonReader(second).Deserialize().ToString().Should().Be("{\"a\":1}");
        }

        [Theory]
        [InlineData("{a:1};")]
        [InlineData("{a:1} {b:2}")]
        [InlineData("[1,2],")]
        [InlineData("{a:'it\\'s'} x")]
        [InlineData("{\"a\":\"x\\qy\"}")]
        [InlineData("{a:'\\u12G4'}")]
        [InlineData("{a:'x")]
        [InlineData("'x")]
        [InlineData("{a:1")]
        public void A_text_that_is_not_one_value_is_a_LiteException(string json)
        {
            FluentActions.Invoking(() => JsonSerializer.Deserialize(json)).Should().Throw<LiteException>()
                .Which.ErrorCode.Should().Be(LiteException.UNEXPECTED_TOKEN);

            // The expression function answers null for a text it cannot read, never with an exception.
            BsonExpression.Create("JSON($.text)").ExecuteScalar(new BsonDocument { ["text"] = json }).IsNull.Should().BeTrue();
        }

        [Theory]
        [InlineData(" {a:1} -- comment", "{\"a\":1}")]
        [InlineData("{a:'it\\'s'}", "{\"a\":\"it's\"}")]
        [InlineData("", "null")]
        public void A_text_with_one_value_is_read(string json, string expected) =>
            JsonSerializer.Serialize(JsonSerializer.Deserialize(json)).Should().Be(expected);

        private static List<string> Read(System.Func<BsonValue> next)
        {
            var values = new List<string>();
            for (var value = next(); !value.IsNull; value = next()) values.Add(value.ToString());
            return values;
        }

        /// <summary>Fails the test, where a connection would block, when more is read than was sent.</summary>
        private sealed class EndlessReader : StringReader
        {
            internal EndlessReader(string sent) : base(sent) { }

            public override int Read()
            {
                var value = base.Read();
                if (value < 0) throw new IOException("Read beyond what was sent");
                return value;
            }
        }
    }
}
