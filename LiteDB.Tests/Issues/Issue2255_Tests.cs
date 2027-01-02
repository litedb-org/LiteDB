using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

namespace LiteDB.Tests.Issues;

/// <summary>
/// #2255 - non-string dictionary keys (e.g. Dictionary&lt;double,double&gt;) are
/// SERIALIZED with the current culture (key.ToString() => "9,9" under de-DE) but
/// DESERIALIZED with InvariantCulture (ConvertFromInvariantString). Under a
/// comma-decimal culture this silently corrupts/loses the keys on round-trip.
/// Serialization must be culture-invariant to match deserialization.
/// </summary>
public class Issue2255_Tests
{
    [TypeConverter(typeof(DeclaredKeyConverter))]
    public abstract class DeclaredKey
    {
        protected DeclaredKey(int number)
        {
            Number = number;
        }

        public int Number { get; }
    }

    [TypeConverter(typeof(RuntimeKeyConverter))]
    public sealed class FirstKey : DeclaredKey
    {
        public FirstKey(int number) : base(number)
        {
        }
    }

    [TypeConverter(typeof(RuntimeKeyConverter))]
    public sealed class SecondKey : DeclaredKey
    {
        public SecondKey(int number) : base(number)
        {
        }
    }

    public sealed class DeclaredKeyConverter : TypeConverter
    {
        public override bool CanConvertTo(ITypeDescriptorContext context, Type destinationType)
        {
            return destinationType == typeof(string) || base.CanConvertTo(context, destinationType);
        }

        public override object ConvertTo(
            ITypeDescriptorContext context,
            CultureInfo culture,
            object value,
            Type destinationType)
        {
            if (destinationType == typeof(string) && value is DeclaredKey key)
            {
                var kind = key is FirstKey ? "first" : "second";
                return $"{kind}:{key.Number}";
            }

            return base.ConvertTo(context, culture, value, destinationType);
        }
    }

    public sealed class RuntimeKeyConverter : TypeConverter
    {
        public override bool CanConvertTo(ITypeDescriptorContext context, Type destinationType)
        {
            return destinationType == typeof(string) || base.CanConvertTo(context, destinationType);
        }

        public override object ConvertTo(
            ITypeDescriptorContext context,
            CultureInfo culture,
            object value,
            Type destinationType)
        {
            if (destinationType == typeof(string) && value is DeclaredKey key)
            {
                // Both runtime types deliberately use the same text. The declared
                // converter above is what makes their persisted keys unambiguous.
                return key.Number.ToString(CultureInfo.InvariantCulture);
            }

            return base.ConvertTo(context, culture, value, destinationType);
        }
    }

    [TypeConverter(typeof(CollidingKeyConverter))]
    public sealed class CollidingKey
    {
        public CollidingKey(int number)
        {
            Number = number;
        }

        public int Number { get; }
    }

    public sealed class CollidingKeyConverter : TypeConverter
    {
        public override bool CanConvertTo(ITypeDescriptorContext context, Type destinationType)
        {
            return destinationType == typeof(string) || base.CanConvertTo(context, destinationType);
        }

        public override object ConvertTo(
            ITypeDescriptorContext context,
            CultureInfo culture,
            object value,
            Type destinationType)
        {
            if (destinationType == typeof(string) && value is CollidingKey key)
            {
                return key.Number == 1 ? "same" : "SAME";
            }

            return base.ConvertTo(context, culture, value, destinationType);
        }
    }

    private class Row
    {
        public int Id { get; set; }
        public Dictionary<double, double> Values { get; set; }
    }

    [Fact]
    public void Double_dictionary_keys_round_trip_under_comma_decimal_culture()
    {
        var prev = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

            var mapper = new BsonMapper();

            var row = new Row
            {
                Id = 1,
                Values = new Dictionary<double, double> { [9.9] = 1.23, [10.1] = 4.56 }
            };

            var doc = mapper.ToDocument(row);

            // keys must be stored as invariant strings ("9.9"), not "9,9"
            var values = doc["Values"].AsDocument;
            Assert.True(values.ContainsKey("9.9"), "expected invariant key '9.9'");
            Assert.True(values.ContainsKey("10.1"), "expected invariant key '10.1'");

            var back = mapper.Deserialize<Row>(doc);
            Assert.Equal(2, back.Values.Count);
            Assert.Equal(1.23, back.Values[9.9]);
            Assert.Equal(4.56, back.Values[10.1]);
        }
        finally
        {
            CultureInfo.CurrentCulture = prev;
        }
    }

    [Fact]
    public void Double_dictionary_keys_round_trip_through_database_under_comma_decimal_culture()
    {
        var prev = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

            using var db = new LiteDatabase(new MemoryStream());
            var col = db.GetCollection<Row>("rows");

            col.Insert(new Row
            {
                Id = 1,
                Values = new Dictionary<double, double> { [9.9] = 1.23, [10.1] = 4.56 }
            });

            var loaded = col.FindById(1);
            Assert.Equal(2, loaded.Values.Count);
            Assert.Equal(1.23, loaded.Values[9.9]);
            Assert.Equal(4.56, loaded.Values[10.1]);
        }
        finally
        {
            CultureInfo.CurrentCulture = prev;
        }
    }

    [Fact]
    public void Dictionary_keys_should_use_the_declared_key_converter()
    {
        var values = new Dictionary<DeclaredKey, string>
        {
            [new FirstKey(42)] = "first value",
            [new SecondKey(42)] = "second value"
        };

        var document = new BsonMapper().Serialize(values).AsDocument;

        Assert.Equal(2, document.Count);
        Assert.Equal("first value", document["first:42"].AsString);
        Assert.Equal("second value", document["second:42"].AsString);
    }

    [Fact]
    public void Dictionary_key_conversion_should_reject_case_insensitive_collisions()
    {
        var values = new Dictionary<CollidingKey, string>
        {
            [new CollidingKey(1)] = "first",
            [new CollidingKey(2)] = "second"
        };

        var exception = Record.Exception(() => new BsonMapper().Serialize(values));

        Assert.NotNull(exception);
        Assert.Contains("same", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("en-GB")]
    [InlineData("en-US")]
    [InlineData("sv-SE")]
    [InlineData("th-TH")]
    [InlineData("")]
    public void DateTimeOffset_dictionary_keys_round_trip_under_every_culture(string culture)
    {
        // Day and month are both at most 12: read in the wrong order they still are a date.
        var keys = new[]
        {
            new DateTimeOffset(2024, 4, 3, 15, 27, 33, TimeSpan.FromHours(2)).AddTicks(1234567),
            new DateTimeOffset(2024, 4, 13, 0, 0, 0, TimeSpan.FromHours(-5))
        };
        InCulture(culture, () =>
        {
            using var db = new LiteDatabase(new MemoryStream());
            var col = db.GetCollection<DatedRow>("rows");
            col.Insert(new DatedRow { Id = 1, Values = keys.ToDictionary(key => key, key => key.Day) });

            var fields = db.GetCollection("rows").FindById(1)["Values"].AsDocument;
            Assert.Equal(new[] { "2024-04-03T15:27:33.1234567+02:00", "2024-04-13T00:00:00.0000000-05:00" }, fields.Keys);
            var values = col.FindById(1).Values;
            // Not Assert.Equal: it has no native code for a sequence of these types (Native AOT).
            Assert.True(keys.SequenceEqual(values.Keys));
            Assert.All(values, pair => Assert.Equal(pair.Key.Day, pair.Value));
            Assert.True(keys.SelectPlain(key => key.Offset).SequenceEqual(values.Keys.SelectPlain(key => key.Offset)));
        });
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("en-GB")]
    [InlineData("en-US")]
    [InlineData("")]
    public void DateTimeOffset_dictionary_keys_of_earlier_versions_are_read_in_the_culture_that_wrote_them(string culture)
    {
        var key = new DateTimeOffset(2024, 4, 3, 15, 27, 33, TimeSpan.FromHours(2));
        InCulture(culture, () =>
        {
            var existing = new BsonDocument { [key.ToString(CultureInfo.CurrentCulture)] = "saved before upgrade" };
            var mapper = new BsonMapper();

            var values = mapper.Deserialize<Dictionary<DateTimeOffset, string>>(existing);

            Assert.Equal(key, Assert.Single(values).Key);
            Assert.Equal("2024-04-03T15:27:33.0000000+02:00", Assert.Single(mapper.Serialize(values).AsDocument.Keys));
        });
    }

    [Fact]
    public void An_invariant_DateTimeOffset_key_that_is_no_date_in_the_current_culture_is_still_read()
    {
        InCulture("de-DE", () =>
        {
            var existing = new BsonDocument { ["04/13/2024 00:00:00 +02:00"] = "month first" };
            var values = new BsonMapper().Deserialize<Dictionary<DateTimeOffset, string>>(existing);
            Assert.Equal(new DateTimeOffset(2024, 4, 13, 0, 0, 0, TimeSpan.FromHours(2)), Assert.Single(values).Key);
        });
    }

    private static void InCulture(string culture, Action action)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try { action(); }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    private class DatedRow
    {
        public int Id { get; set; }
        public Dictionary<DateTimeOffset, int> Values { get; set; }
    }
}
