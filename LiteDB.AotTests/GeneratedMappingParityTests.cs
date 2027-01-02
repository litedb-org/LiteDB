using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;

using LiteDB.AotTests.Shapes;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static LiteDB.AotTests.SourceGeneratedMappingTestHelper;

namespace LiteDB.AotTests;

/// <summary>
/// Compares the generated mapping of every annotated class in this project with the mapping by reflection: both store the
/// same fields, assign the same IDs, and read what the other one stored. Models/MappingShapes.cs has a class for each shape
/// that the generator accepts; what it refuses is in <see cref="GeneratedModelRuleTests"/>.
/// </summary>
/// <remarks>
/// Differences that are left, all of them only for the annotated class itself and not for the ones it holds: the generated
/// mapping does not store a property without a setter that no constructor takes, stores the fields of a base class first,
/// and keeps the initial value of a number whose stored value is null.
/// </remarks>
[TestClass]
public sealed class GeneratedMappingParityTests
{
    private const string Reflected = "reflected", Generated = "generated";

    private static readonly BsonValue[] _odd =
    [
        BsonValue.Null, true, 0, 1, -1, 2, 65, 200, 300, 70000, int.MinValue, 0L, 1L, 300L, 70000L, 5_000_000_000L, -5_000_000_000L, long.MaxValue, long.MinValue,
        0.0, 1.0, 1.5, 2.5, -1.0, 0.1, 5e9, 1e300, double.NaN, double.PositiveInfinity, double.MaxValue, 1m, 1.5m, 0.1m, 1.2345678901234567890m, decimal.MaxValue,
        "", " ", "x", "xy", "1", "300", "1.5", "One", "one", "None, One", "Missing", new byte[] { 1, 2 }, new BsonValue(Guid.Empty), new BsonValue(ObjectId.Empty),
        new BsonValue(new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc)), BsonValue.MinValue, BsonValue.MaxValue,
        new BsonArray(), new BsonArray("a", BsonValue.Null, ""), new BsonArray(1, "a"), new BsonDocument(), new BsonDocument { ["a"] = 1, ["B"] = new BsonArray(1, BsonValue.Null) }
    ];

    public static IEnumerable<object[]> Models => typeof(GeneratedMappingParityTests).Assembly.GetTypes()
        .Where(static type => type.GetCustomAttribute<BsonSourceGeneratedAttribute>() is not null)
        // Probes for differences: which method reads, which setters run, and what an accessor that throws does.
        .Where(static type => type != typeof(ReadMethodRecord) && type != typeof(LoggedRecord) && type != typeof(ThrowingSetterRecord))
        .OrderBy(static type => type.FullName, StringComparer.Ordinal)
        .Select(static type => new object[] { type.FullName! });

    [TestMethod]
    [DynamicData(nameof(Models))]
    public void GeneratedMapping_StoresAndReadsLikeReflection(string model) => Run(nameof(CompareStoredEntities), model);

    /// <summary>
    /// Where reflection can read a value, generated mapping gives the same. Otherwise it fails too, unless the number
    /// that it reads is the stored one.
    /// </summary>
    [TestMethod]
    [DynamicData(nameof(Models))]
    public void GeneratedMapping_ReadsOddValuesLikeReflectionOrRefusesThem(string model) => Run(nameof(CompareOddValues), model);

    private static void Run(string method, string model)
    {
        var type = typeof(GeneratedMappingParityTests).Assembly.GetType(model, throwOnError: true)!;
        typeof(GeneratedMappingParityTests).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(type).CreateDelegate<Action>()();
    }

    private static void CompareStoredEntities<T>() where T : class
    {
        for (var settings = 0; settings < 16; settings++)
        {
            for (var variant = 0; variant < 6; variant++)
            {
                // Only the mapping by reflection calls these getters, so a value they do not expect fails only there.
                if (Computed<T>().Any(property => Catch(() => property.GetValue(Create<T>(variant))) is not null)) continue;

                var mapper = CreateGeneratedMapper();
                mapper.SerializeNullValues = (settings & 1) != 0;
                mapper.TrimWhitespace = (settings & 2) != 0;
                mapper.EmptyStringToNull = (settings & 4) != 0;
                mapper.EnumAsInteger = (settings & 8) != 0;
                using var database = new LiteDatabase(new MemoryStream(), mapper);
                var reflected = database.GetCollection<T>(Reflected);
                var generated = database.GetGeneratedCollection<T>(Generated);
                var hint = $"settings {settings}, variant {variant}";
                Assert.AreEqual(reflected.AutoId, generated.AutoId, hint);

                // The second insert gets the next ID, or is refused because of the same one.
                for (var insert = 0; insert < 2; insert++)
                {
                    var (first, second) = (Create<T>(variant), Create<T>(variant));
                    var firstError = Catch(() => reflected.Insert(first));
                    var secondError = Catch(() => generated.Insert(second));
                    Assert.AreEqual(firstError?.Message, secondError?.Message, hint);
                    AssertSameEntities(database, first, second, hint);
                }

                var (updatedFirst, updatedSecond) = (Create<T>(variant), Create<T>(variant));
                Assert.AreEqual(Catch(() => reflected.Upsert(updatedFirst))?.Message, Catch(() => generated.Upsert(updatedSecond))?.Message, hint);
                AssertSameEntities(database, updatedFirst, updatedSecond, hint);

                var documents = AssertSameDocuments<T>(database, hint);
                foreach (var name in new[] { Reflected, Generated })
                {
                    var expected = database.GetCollection<T>(name).FindAll().Select(Describe).ToArray();
                    Assert.AreEqual(documents, expected.Length, hint);
                    CollectionAssert.AreEqual(expected, database.GetGeneratedCollection<T>(name).FindAll().Select(Describe).ToArray(), hint);
                }
            }
        }
    }

    private static void CompareOddValues<T>() where T : class
    {
        using var database = new LiteDatabase(new MemoryStream(), CreateGeneratedMapper());
        var reflected = database.GetCollection<T>(Reflected);
        var generated = database.GetGeneratedCollection<T>(Reflected);
        var documents = database.GetCollection(Reflected);
        reflected.Insert(Create<T>(1));
        var stored = documents.FindAll().Single();
        var failures = new List<string>();
        foreach (var member in generated.EntityMapper.Members)
        {
            var property = typeof(T).GetProperties().First(property => property.Name == member.MemberName);
            foreach (var odd in _odd.Append(null))
            {
                var document = new BsonDocument(stored);
                if (odd is null) document.Remove(member.FieldName);
                else document[member.FieldName] = odd;
                if (member.FieldName == "_id" && (odd is null || odd.IsNull || odd.IsMinValue || odd.IsMaxValue)) continue;

                // Not every value can be an ID after an auto ID.
                documents.DeleteAll();
                if (Catch(() => documents.Insert(document)) is not null) continue;
                T? expected = null, actual = null;
                var expectedError = Catch(() => expected = reflected.FindAll().Single());
                var actualError = Catch(() => actual = generated.FindAll().Single());
                var hint = $"{member.MemberName} = {odd?.Type.ToString() ?? "missing"} {odd}: ";
                if (expectedError is null)
                {
                    // Reflection reads another container as an empty one, which loses its content.
                    if (actualError is not null && odd is { IsDocument: true } or { IsArray: true }) continue;
                    if (actualError is not null || Describe(expected!) != Describe(actual!))
                    {
                        failures.Add(hint + (actualError?.Message ?? Describe(actual!)) + " instead of " + Describe(expected!));
                    }
                }
                else if (actualError is null && odd is not { IsNull: true })
                {
                    var read = new BsonMapper { EmptyStringToNull = false, TrimWhitespace = false }.Serialize(property.PropertyType, property.GetValue(actual));
                    if (!Equals(odd!.RawValue, read.IsNumber ? Convert.ChangeType(read.RawValue, odd.RawValue.GetType(), CultureInfo.InvariantCulture) : read.RawValue)) failures.Add($"{hint}read as {read} instead of {expectedError.Message}");
                }
            }
        }

        Assert.AreEqual(0, failures.Count, string.Join("\n", failures).Replace('\0', '?'));
    }

    private static void AssertSameEntities<T>(LiteDatabase database, T first, T second, string hint) where T : class
    {
        if (Describe(first) == Describe(second)) return;

        // Every ObjectId and Guid is a new one.
        var id = database.GetGeneratedCollection<T>(Generated).EntityMapper.Id;
        var property = typeof(T).GetProperty(id.MemberName)!;
        Assert.IsTrue(IsUnique(new BsonMapper().Serialize(property.PropertyType, property.GetValue(first))), hint);
        Assert.IsTrue(IsUnique(new BsonMapper().Serialize(property.PropertyType, property.GetValue(second))), hint);
        property.SetValue(second, property.GetValue(first));
        Assert.AreEqual(Describe(first), Describe(second), hint);
    }

    private static int AssertSameDocuments<T>(LiteDatabase database, string hint)
    {
        var reflected = database.GetCollection(Reflected).FindAll().ToArray();
        var generated = database.GetCollection(Generated).FindAll().ToArray();
        Assert.AreEqual(reflected.Length, generated.Length, hint);
        foreach (var (expected, actual) in reflected.Zip(generated))
        {
            foreach (var property in Computed<T>()) expected.Remove(property.Name);
            if (IsUnique(expected["_id"]) && IsUnique(actual["_id"])) actual["_id"] = expected["_id"];

            // The bytes also show the types of numbers.
            Assert.AreEqual(Convert.ToHexString(Serialize(expected)), Convert.ToHexString(Serialize(actual)), $"{hint}: {expected} {actual}");
        }

        return reflected.Length;
    }

    private static IEnumerable<PropertyInfo> Computed<T>() => typeof(T).GetProperties().Where(static property => property.SetMethod is null &&
        !typeof(T).GetConstructors().Any(constructor => constructor.GetParameters().Any(parameter =>
            parameter.ParameterType == property.PropertyType && string.Equals(parameter.Name, property.Name, StringComparison.OrdinalIgnoreCase))));

    private static bool IsUnique(BsonValue id) => id.IsObjectId && id.AsObjectId != ObjectId.Empty || id.IsGuid && id.AsGuid != Guid.Empty;

    private static byte[] Serialize(BsonDocument document) => BsonSerializer.Serialize(
        new BsonDocument(document.OrderBy(static field => field.Key, StringComparer.Ordinal).ToDictionary(static field => field.Key, static field => field.Value)));

    private static IEnumerable<PropertyInfo> DeclaredProperties(Type type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var property in current.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                yield return property;
            }
        }
    }

    /// <summary>All properties with a setter, also hidden and ignored ones.</summary>
    private static string Describe(object entity) => string.Join("; ", DeclaredProperties(entity.GetType())
        .Where(static property => property.SetMethod is not null && !property.SetMethod.IsStatic)
        .Select(property => property.DeclaringType!.Name + "." + property.Name + " = " + DescribeValue(property.GetValue(entity))));

    private static string DescribeValue(object? value) => value switch
    {
        null => "null",
        string text => "\"" + text + "\"",
        char character => "char " + (int)character,
        byte[] bytes => "bytes " + Convert.ToHexString(bytes),
        BsonValue bson => "bson " + bson.Type + " " + bson,
        IDictionary dictionary => dictionary.GetType().Name + " {" + string.Join(", ", dictionary.Keys.Cast<object>().Select(key => key + ": " + DescribeValue(dictionary[key]))) + "}",
        IEnumerable items => items.GetType().Name + " [" + string.Join(", ", items.Cast<object?>().Select(DescribeValue)) + "]",
        DateTime date => date.ToString("O", CultureInfo.InvariantCulture) + " " + date.Kind,
        DateTimeOffset date => date.ToString("O", CultureInfo.InvariantCulture),
        Enum => value.GetType().Name + " " + value,
        _ when IsModel(value.GetType()) => value.GetType().Name + "(" + Describe(value) + ")",
        _ => value.GetType().Name + " " + string.Format(CultureInfo.InvariantCulture, "{0}", value)
    };

    private static T Create<T>(int variant)
    {
        return (T)CreateEntity(typeof(T), variant, 0);
    }

    private static bool IsModel(Type type) => type.IsClass && !type.IsArray && type.Namespace?.StartsWith("LiteDB.AotTests", StringComparison.Ordinal) == true;

    private static object CreateEntity(Type type, int variant, int depth)
    {
        object? CreateMember(string name, Type memberType)
        {
            var isId = name.EndsWith("id", StringComparison.OrdinalIgnoreCase) || name == "Key";
            if (variant > 0 && (variant < 5 || !isId)) return CreateValue(memberType, variant, depth + 1);
            return memberType.IsValueType ? Activator.CreateInstance(memberType) : null;
        }

        object entity;
        if (type.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes) is not null)
        {
            entity = Activator.CreateInstance(type, nonPublic: true)!;
        }
        else
        {
            var constructor = type.GetConstructors().MaxBy(static constructor => constructor.GetParameters().Length)!;
            entity = constructor.Invoke(constructor.GetParameters().Select(parameter => CreateMember(parameter.Name!, parameter.ParameterType)).ToArray());
        }

        if (variant == 0) return entity;

        foreach (var property in DeclaredProperties(type).Where(static property => property.SetMethod is { IsPublic: true, IsStatic: false }))
        {
            var isId = property.Name.EndsWith("id", StringComparison.OrdinalIgnoreCase) || property.Name == "Key";
            if (variant < 5 || !isId) property.SetValue(entity, CreateValue(property.PropertyType, variant, depth + 1));
        }

        return entity;
    }

    /// <summary>A list, set, array or dictionary with other values than strings, or an interface of one.</summary>
    private static object? CreateCollection(Type type, int variant, int depth)
    {
        if (variant == 4) return null;
        var isMap = type.IsGenericType && type.GetGenericArguments().Length == 2;
        var item = type.IsArray ? type.GetElementType()! : type.GetGenericArguments().Last();
        var values = variant == 3 ? [] : new[] { CreateValue(item, variant, depth), CreateValue(item, 5, depth) };
        if (isMap)
        {
            var map = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string), item))!;
            foreach (var value in values) map.Add("key " + map.Count, value);
            return map;
        }

        var array = Array.CreateInstance(item, values.Length);
        for (var i = 0; i < values.Length; i++) array.SetValue(values[i], i);
        if (type.IsAssignableFrom(array.GetType())) return array;
        var collection = type.IsInterface ? typeof(HashSet<>).MakeGenericType(item) : type;
        return Activator.CreateInstance(collection, array);
    }

    private static object? CreateValue(Type type, int variant, int depth)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying) return variant == 4 ? null : CreateValue(underlying, variant, depth);
        if (type.IsEnum) return variant == 4 ? Enum.ToObject(type, 3) : Enum.GetValues(type).GetValue(variant % Enum.GetValues(type).Length);
        if (type.IsPrimitive || type == typeof(decimal) || type == typeof(DateTime) || type == typeof(DateTimeOffset))
        {
            if (variant is 2 or 3 && type != typeof(bool)) return type.GetField(variant == 2 ? "MaxValue" : "MinValue")!.GetValue(null);
            if (type == typeof(bool)) return variant % 2 == 1;
            if (type == typeof(char)) return 'a';
            var date = new DateTime(2024, 1, 2, 3, 4, 5, 678, 901, DateTimeKind.Utc);
            if (type == typeof(DateTime)) return variant == 1 ? date : DateTime.SpecifyKind(date, DateTimeKind.Local);
            if (type == typeof(DateTimeOffset)) return new DateTimeOffset(date).ToOffset(TimeSpan.FromHours(variant));
            return Convert.ChangeType(variant, type, CultureInfo.InvariantCulture);
        }

        if (type == typeof(Guid)) return new Guid(variant, 0, 0, new byte[8]);
        if (type == typeof(ObjectId)) return variant == 4 ? null : new ObjectId(variant, 0, 0, 0);
        if (type == typeof(string)) return variant switch { 1 => "text", 2 => " padded\t", 3 => "", 4 => null, _ => "   " };
        if (type == typeof(byte[])) return variant switch { 3 => Array.Empty<byte>(), 4 => null, _ => new byte[] { 0, 255, (byte)variant } };
        if (type == typeof(List<string>)) return variant switch { 3 => new List<string>(), 4 => null, _ => new List<string> { "a", " b ", "", null! } };
        if (type == typeof(string[])) return ((List<string>?)CreateValue(typeof(List<string>), variant, depth))?.ToArray();
        if (type == typeof(Dictionary<string, object>))
        {
            return variant switch
            {
                3 => new Dictionary<string, object?>(),
                4 => null,
                _ => new Dictionary<string, object?>
                {
                    ["null"] = null, [""] = 1, ["Int64"] = 2L, ["Double"] = 1.5, ["Decimal"] = 1.50m, ["Text"] = " a ", ["Empty"] = " ", ["Bytes"] = new byte[] { 1 },
                    ["ObjectId"] = new ObjectId(1, 2, 3, 4), ["Guid"] = Guid.Empty, ["Bool"] = true, ["Date"] = new DateTime(2024, 1, 2, 3, 4, 5, 678, 901, DateTimeKind.Utc),
                    ["Int16"] = (short)-1, ["UInt16"] = ushort.MaxValue, ["Byte"] = (byte)255, ["SByte"] = (sbyte)-1, ["UInt32"] = uint.MaxValue, ["UInt64"] = ulong.MaxValue,
                    ["Single"] = 0.1f, ["Char"] = 'c', ["Enum"] = UInt64Kind.Last, ["ByteEnum"] = ByteKind.One, ["Bson"] = new BsonArray(1, "a"),
                    ["Nested"] = new Dictionary<string, object?> { ["List"] = new List<object?> { 1, null, new[] { "a", " " } }, ["Map"] = new Dictionary<string, object?>() }
                }
            };
        }

        // Some classes contain themselves.
        if (IsModel(type)) return variant == 4 || depth > 3 ? null : CreateEntity(type, variant, depth);
        if (type.IsArray || type.IsGenericType) return CreateCollection(type, variant, depth);
        throw new NotSupportedException("There is no sample of " + type);
    }

    private static Exception? Catch(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception error)
        {
            return error;
        }
    }
}
