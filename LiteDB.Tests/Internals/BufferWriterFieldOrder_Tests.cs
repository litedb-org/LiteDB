using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Documents written by the engine against a separate, deliberately plain BSON encoder.
    /// </summary>
    public class BufferWriterFieldOrder_Tests
    {
        private static readonly BsonValue[] Values =
        {
            BsonValue.Null, BsonValue.MinValue, BsonValue.MaxValue, int.MinValue, long.MaxValue, double.NaN, -0.0, 1.25m, "héllo 世界", "",
            new byte[] { 0, 1, 255 }, new byte[0], new Guid("00112233-4455-6677-8899-aabbccddeeff"), new ObjectId("0102030405060708090a0b0c"),
            true, false, new DateTime(2026, 9, 1, 2, 3, 4, DateTimeKind.Utc), DateTime.MinValue, new BsonVector(new[] { 1f, -2f }),
            new BsonDocument(), new BsonArray(), new BsonDocument { ["b"] = 1, ["_ID"] = 2, ["a"] = new BsonDocument { ["z"] = 1, ["_id"] = "in" } },
            new BsonArray { 1, new BsonDocument { ["x"] = 1, ["_id"] = 2 }, new BsonArray { "n" } }
        };

        [Fact]
        public void Random_documents_have_the_id_first_and_then_insertion_order()
        {
            var random = new Random(3184);
            for (var trial = 0; trial < 1500; trial++)
            {
                var count = random.Next(12);
                var idAt = random.Next(-2, count + 1); // before, between, after, or no _id at all
                var document = new BsonDocument();
                for (var i = 0; i <= count; i++)
                {
                    if (i == idAt) document[new[] { "_id", "_ID", "_Id" }[random.Next(3)]] = Values[random.Next(Values.Length)];
                    document["f" + i] = Values[random.Next(Values.Length)];
                }
                // A removed field leaves a hole that the next one fills, which changes the dictionary order.
                if (count > 4 && document.Remove("f2")) document["late"] = 1;

                var expected = Encode(document);
                Write(document, expected.Length).Should().Equal(expected);
                Write(document, random.Next(1, 40)).Should().Equal(expected);
            }
        }

        private static byte[] Write(BsonDocument document, int segment)
        {
            var bytes = new byte[document.GetBytesCount(true)];
            var segments = Enumerable.Range(0, (bytes.Length + segment - 1) / segment)
                .Select(i => new BufferSlice(bytes, i * segment, Math.Min(segment, bytes.Length - i * segment))).ToArray();
            using (var writer = new BufferWriter(segments))
            {
                writer.WriteDocument(document, true).Should().Be(bytes.Length);
                writer.Position.Should().Be(bytes.Length);
            }
            return bytes;
        }

        private static byte[] Encode(BsonDocument document)
        {
            // The id is stored under its canonical name, whatever casing the caller used.
            var id = document.Where(x => x.Key.ToLowerInvariant() == "_id").Select(x => new KeyValuePair<string, BsonValue>("_id", x.Value));
            return Frame(id.Concat(document.Where(x => x.Key.ToLowerInvariant() != "_id")), document.GetBytesCount(true));
        }

        private static byte[] Frame(IEnumerable<KeyValuePair<string, BsonValue>> fields, int length)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(length);
            foreach (var field in fields)
            {
                var value = Payload(field.Value, out var type);
                writer.Write(type);
                writer.Write(Encoding.UTF8.GetBytes(field.Key));
                writer.Write((byte)0);
                writer.Write(value);
            }
            writer.Write((byte)0);
            return stream.ToArray();
        }

        private static byte[] Payload(BsonValue value, out byte type)
        {
            byte[] Join(params byte[][] parts) => parts.SelectMany(x => x).ToArray();
            switch (value.Type)
            {
                case BsonType.Null: type = 0x0A; return new byte[0];
                case BsonType.MinValue: type = 0xFF; return new byte[0];
                case BsonType.MaxValue: type = 0x7F; return new byte[0];
                case BsonType.Int32: type = 0x10; return BitConverter.GetBytes(value.AsInt32);
                case BsonType.Int64: type = 0x12; return BitConverter.GetBytes(value.AsInt64);
                case BsonType.Double: type = 0x01; return BitConverter.GetBytes(value.AsDouble);
                case BsonType.Decimal: type = 0x13; return decimal.GetBits(value.AsDecimal).SelectMany(BitConverter.GetBytes).ToArray();
                case BsonType.Boolean: type = 0x08; return new[] { (byte)(value.AsBoolean ? 1 : 0) };
                case BsonType.ObjectId: type = 0x07; return value.AsObjectId.ToByteArray();
                case BsonType.Guid: type = 0x05; return Join(BitConverter.GetBytes(16), new byte[] { 4 }, value.AsGuid.ToByteArray());
                case BsonType.Binary: type = 0x05; return Join(BitConverter.GetBytes(value.AsBinary.Length), new byte[] { 0 }, value.AsBinary);
                case BsonType.String:
                    type = 0x02;
                    var text = Encoding.UTF8.GetBytes(value.AsString);
                    return Join(BitConverter.GetBytes(text.Length + 1), text, new byte[] { 0 });
                case BsonType.DateTime:
                    type = 0x09;
                    var date = value.AsDateTime == DateTime.MinValue ? DateTime.MinValue : value.AsDateTime.ToUniversalTime();
                    return BitConverter.GetBytes((long)(date - new DateTime(1970, 1, 1)).TotalMilliseconds);
                case BsonType.Vector:
                    type = 0x64;
                    return Join(BitConverter.GetBytes((ushort)value.AsVector.Length), value.AsVector.SelectMany(BitConverter.GetBytes).ToArray());
                case BsonType.Document: type = 0x03; return Encode(value.AsDocument);
                case BsonType.Array:
                    type = 0x04;
                    return Frame(value.AsArray.Select((x, i) => new KeyValuePair<string, BsonValue>(i.ToString(), x)), value.GetBytesCount(true));
                default: throw new NotSupportedException();
            }
        }
    }
}
