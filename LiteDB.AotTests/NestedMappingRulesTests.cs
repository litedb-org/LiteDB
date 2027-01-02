using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using LiteDB.Engine;
using LiteDB.Generated;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests;

/// <summary>What generated mapping of nested values refuses, and where it must stop like the runtime mapper.</summary>
[TestClass]
public sealed class NestedMappingRulesTests
{
    private const string TooDeep = "too deep";

    private static LiteDatabase Open(BsonMapper? mapper = null, bool throughDocuments = false)
    {
        mapper ??= new BsonMapper();
        LiteDbGeneratedMappings.Register(mapper);
        var settings = new EngineSettings { DataStream = new MemoryStream() };
        if (throughDocuments) settings.ReadTransform = static (_, value) => value;
        return new LiteDatabase(new LiteEngine(settings), mapper);
    }

    [TestMethod]
    public void DerivedInstance_IsRefusedAndNothingIsStored()
    {
        using var database = Open();
        var orders = database.GetGeneratedCollection<NestedOrder>("orders");
        foreach (var order in new[]
        {
            new NestedOrder { Id = 1, Home = new NestedDerivedAddress() },
            new NestedOrder { Id = 1, Places = new() { ["a"] = new NestedDerivedAddress() } }
        })
        {
            var error = Assert.ThrowsException<NotSupportedException>(() => orders.Insert(order));
            StringAssert.Contains(error.Message, typeof(NestedDerivedAddress).FullName);
            StringAssert.Contains(error.Message, "'" + typeof(NestedAddress).FullName + "'");
        }
        Assert.AreEqual(0, orders.Count());

        orders.Insert(new NestedOrder { Id = 1 });
        Assert.ThrowsException<NotSupportedException>(() => orders.Update(new NestedOrder { Id = 1, Work = new NestedDerivedAddress() }));
        Assert.AreEqual("initial", orders.FindById(1).Work.City);
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void StoredTypeName_IsAcceptedForTheDeclaredTypeOnly(bool throughDocuments)
    {
        using var database = Open(throughDocuments: throughDocuments);
        var runtime = database.GetCollection<NestedOrder>("orders");
        runtime.Insert(new NestedOrder { Id = 1, Home = new NestedDerivedAddress { City = "x" } });
        runtime.Insert(new NestedOrder { Id = 2, Places = new() { ["a"] = new NestedDerivedAddress() } });
        var raw = database.GetCollection("orders");
        var name = typeof(NestedAddress).FullName + ", " + typeof(NestedAddress).Assembly.GetName().Name;
        raw.Insert(new BsonDocument { ["_id"] = 3, ["Home"] = new BsonDocument { ["_type"] = name, ["town"] = "y" } });
        raw.Insert(new BsonDocument { ["_id"] = 4, ["Home"] = new BsonDocument { ["_type"] = 5, ["town"] = "z" } });
        raw.Insert(new BsonDocument { ["_id"] = 5, ["Home"] = new BsonDocument { ["_type"] = "No.Such, Type" } });

        var orders = database.GetGeneratedCollection<NestedOrder>("orders");
        foreach (var id in new[] { 1, 2, 5 })
        {
            var error = Assert.ThrowsException<NotSupportedException>(() => orders.FindById(id));
            StringAssert.Contains(error.Message, "'" + typeof(NestedAddress).FullName + "'");
        }
        foreach (var id in new[] { 3, 4 })
        {
            Assert.AreEqual(runtime.FindById(id).Home!.City, orders.FindById(id).Home!.City);
        }
        Assert.IsInstanceOfType(runtime.FindById(1).Home, typeof(NestedDerivedAddress));
    }

    [TestMethod]
    public void Depth_EndsWhereItEndsForTheRuntimeMapper()
    {
        static T Chain<T>(int length, Func<T?, int, T> add) where T : class
        {
            T? result = null;
            for (var i = 0; i < length; i++) result = add(result, i);
            return result!;
        }

        foreach (var nulls in new[] { false, true })
        {
            for (var length = 1; length <= 23; length++)
            {
                AssertSameLimit(nulls, Chain<NodeRecord>(length, (next, i) => new NodeRecord { Id = i + 1, Next = next }));
                AssertSameLimit(nulls, Chain<NodeRecord>(length, (next, i) => new NodeRecord { Id = i + 1, Children = next == null ? [] : [next] }));
                AssertSameLimit(nulls, Chain<NodeRecord>(length, (next, i) => new NodeRecord { Id = i + 1, Children = next == null ? [] : [null!], Next = next }));
                AssertSameLimit(nulls, Chain<BareNodeRecord>(length, (next, _) => new BareNodeRecord { Next = next }));
                AssertSameLimit(nulls, Chain<BareNodeRecord>(length, (next, _) => new BareNodeRecord { Next = next, Text = next == null ? "end" : null }));
                AssertSameLimit(nulls, Chain<BareNodeRecord>(length, (next, _) => new BareNodeRecord { Children = next == null ? [] : [next] }));
                AssertSameLimit(nulls, Chain<BareNodeRecord>(length, (next, _) => new BareNodeRecord { Named = next == null ? [] : new() { ["a"] = next } }));
                AssertSameLimit(nulls, Chain<BareNodeRecord>(length, (next, _) => new BareNodeRecord { Named = next == null ? new() { ["a"] = null! } : null, Next = next }));
                AssertSameLimit(nulls, Chain<BareNodeRecord>(length, (next, _) => new BareNodeRecord { Tags = next == null ? ["t"] : null, Next = next }));
                AssertSameLimit(nulls, Chain<BareNodeRecord>(length, (next, _) => new BareNodeRecord { Codes = next == null ? [null] : [], Next = next }));
            }
        }

        var cycle = new NodeRecord { Id = 1 };
        cycle.Children = [cycle];
        Assert.IsFalse(AssertSameLimit(false, cycle));
        Assert.IsTrue(AssertSameLimit(false, new NodeRecord { Id = 1 }));
    }

    /// <summary>Both mappers store the same or both find the entity too deep. Returns whether it was stored.</summary>
    private static bool AssertSameLimit<T>(bool serializeNulls, T entity)
    {
        var expected = Depth(() => new BsonMapper { SerializeNullValues = serializeNulls }.ToDocument(entity).ToString());
        using var database = Open(new BsonMapper { SerializeNullValues = serializeNulls });
        var actual = Depth(() =>
        {
            database.GetGeneratedCollection<T>("rows").Insert(entity);
            var document = database.GetCollection("rows").FindAll().Single();
            // An entity without an ID gets one.
            if (typeof(T).GetProperty("Id") == null) document.Remove("_id");
            return document.ToString();
        });
        Assert.AreEqual(expected, actual);
        return expected != TooDeep;
    }

    private static string Depth(Func<string> serialize)
    {
        try { return serialize(); }
        catch (LiteException error) when (error.ErrorCode == LiteException.DOCUMENT_MAX_DEPTH) { return TooDeep; }
    }

    [TestMethod]
    public void DeepDocuments_AreReadLikeByTheRuntimeMapper()
    {
        var document = new BsonDocument { ["_id"] = 0 };
        for (var i = 1; i < 60; i++) document = new BsonDocument { ["_id"] = i, [i % 2 == 0 ? "Next" : "Children"] = i % 2 == 0 ? document : new BsonArray { document } };
        foreach (var throughDocuments in new[] { false, true })
        {
            using var database = Open(throughDocuments: throughDocuments);
            database.GetCollection("nodes").Insert(document);
            var expected = NestedDescription.Of(database.GetCollection<NodeRecord>("nodes").FindById(59));
            Assert.AreEqual(expected, NestedDescription.Of(database.GetGeneratedCollection<NodeRecord>("nodes").FindById(59)));
        }
    }

    [TestMethod]
    public void EmittedReads_BuildNoDocuments()
    {
        static long Read(bool throughDocuments)
        {
            using var database = Open(throughDocuments: throughDocuments);
            var orders = database.GetGeneratedCollection<NestedOrder>("orders");
            orders.Insert(Enumerable.Range(1, 200).Select(id => new NestedOrder
            {
                Id = id, Home = new NestedAddress { City = "Vienna", Country = "AT" },
                Lines = Enumerable.Range(1, 5).Select(number => new NestedOrder.Line { Sku = "sku", Quantity = number, Price = 1.5m, State = GeneratedScalarState.Ready }).ToList()
            }));
            void Run() => Assert.AreEqual(1000, orders.FindAll().Sum(order => order.Lines!.Count));
            for (var i = 0; i < 4; i++) Run(); // caches, lazy state and tiering
            return Tests.ThreadAllocation.Measure(Run) / 200;
        }

        var direct = Read(throughDocuments: false);
        var documents = Read(throughDocuments: true);
        Assert.IsTrue(direct < documents / 2, $"{direct} B per entity directly, {documents} B through documents.");
        Console.WriteLine($"{direct} B per entity directly, {documents} B through documents.");
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void StoredNull_ForAValueTypeItem_IsReadLikeByTheRuntimeMapper(bool throughDocuments)
    {
        using var database = Open(throughDocuments: throughDocuments);
        var array = new BsonArray { 1, BsonValue.Null, 2 };
        database.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1, ["NumberArray"] = array, ["NumberSet"] = array });
        database.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2, ["Numbers"] = array });
        database.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 3, ["Counts"] = new BsonDocument { ["a"] = BsonValue.Null } });
        database.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 4, ["Counts"] = new BsonDocument { ["b"] = 1, ["_ID"] = 2 } });
        var runtime = database.GetCollection<CollectionShapesRecord>("rows");
        var generated = database.GetGeneratedCollection<CollectionShapesRecord>("rows");

        Assert.AreEqual(NestedDescription.Of(runtime.FindById(1)), NestedDescription.Of(generated.FindById(1)));
        Assert.AreEqual(NestedDescription.Of(runtime.FindById(4)), NestedDescription.Of(generated.FindById(4)));
        CollectionAssert.AreEqual(new[] { 1, 0, 2 }, generated.FindById(1).NumberArray);
        foreach (var id in new[] { 2, 3 })
        {
            Assert.ThrowsException<LiteException>(() => runtime.FindById(id));
            StringAssert.Contains(Assert.ThrowsException<InvalidCastException>(() => generated.FindById(id)).Message, "null");
        }
    }

    [TestMethod]
    public void Dictionaries_RefuseWhatCannotBeReadBack()
    {
        using var database = Open();
        var rows = database.GetGeneratedCollection<CollectionShapesRecord>("rows");
        var error = Assert.ThrowsException<LiteException>(() => rows.Insert(new CollectionShapesRecord { Counts = new() { ["a"] = 1, ["A"] = 2 } }));
        StringAssert.Contains(error.Message, "same BSON field name 'A'");
        StringAssert.Contains(Assert.ThrowsException<NotSupportedException>(() => rows.Insert(new CollectionShapesRecord { Labels = new GenericOnlyDictionary() })).Message,
            nameof(GenericOnlyDictionary));
        foreach (var row in new[]
        {
            new CollectionShapesRecord { Values = new() { ["a"] = 1, ["A"] = 2 } },
            new CollectionShapesRecord { Values = new() { ["x"] = new Dictionary<string, object?> { ["a"] = 1, ["A"] = 2 } } },
            new CollectionShapesRecord { Dynamic = [new() { ["a"] = 1, ["A"] = 2 }] }
        })
        {
            Assert.ThrowsException<LiteException>(() => new BsonMapper().ToDocument(row));
            StringAssert.Contains(Assert.ThrowsException<LiteException>(() => rows.Insert(row)).Message, "same BSON field name 'A'");
        }

        var deep = new Dictionary<string, object?>();
        for (var i = 0; i < 30; i++) deep = new Dictionary<string, object?> { ["next"] = deep };
        Assert.AreEqual(LiteException.DOCUMENT_MAX_DEPTH, Assert.ThrowsException<LiteException>(() => rows.Insert(new CollectionShapesRecord { Values = deep })).ErrorCode);
        Assert.AreEqual(0, rows.Count());
    }

    [TestMethod]
    public void MapperSettingsForANestedType_AreRefusedForTheWholeEntity()
    {
        foreach (var configure in new Action<BsonMapper>[]
        {
            mapper => mapper.RegisterType<NestedAddress>(_ => "text", _ => new NestedAddress()),
            mapper => mapper.Entity<NestedAddress>().Ignore(address => address.City),
            mapper => mapper.ResolveMember = (type, _, member) => { if (type == typeof(NestedAddress)) member.FieldName += "2"; },
            mapper => mapper.ResolveFieldName = name => name.ToLowerInvariant(),
            mapper => mapper.MaxDepth = 5
        })
        {
            var mapper = new BsonMapper();
            configure(mapper);
            using var database = Open(mapper);
            Assert.ThrowsException<InvalidOperationException>(() => database.GetGeneratedCollection<NestedOrder>("orders"));
        }
    }

    /// <summary>A dictionary the runtime mapper takes for a list of pairs.</summary>
    private sealed class GenericOnlyDictionary : IDictionary<string, string?>
    {
        private readonly Dictionary<string, string?> _values = new() { ["a"] = "b" };

        public string? this[string key] { get => _values[key]; set => _values[key] = value; }
        public ICollection<string> Keys => _values.Keys;
        public ICollection<string?> Values => _values.Values;
        public int Count => _values.Count;
        public bool IsReadOnly => false;
        public void Add(string key, string? value) => _values.Add(key, value);
        public void Add(KeyValuePair<string, string?> item) => _values.Add(item.Key, item.Value);
        public void Clear() => _values.Clear();
        public bool Contains(KeyValuePair<string, string?> item) => _values.Contains(item);
        public bool ContainsKey(string key) => _values.ContainsKey(key);
        public void CopyTo(KeyValuePair<string, string?>[] array, int arrayIndex) => throw new NotSupportedException();
        public IEnumerator<KeyValuePair<string, string?>> GetEnumerator() => _values.GetEnumerator();
        public bool Remove(string key) => _values.Remove(key);
        public bool Remove(KeyValuePair<string, string?> item) => _values.Remove(item.Key);
        public bool TryGetValue(string key, out string? value) => _values.TryGetValue(key, out value);
        IEnumerator IEnumerable.GetEnumerator() => _values.GetEnumerator();
    }
}
