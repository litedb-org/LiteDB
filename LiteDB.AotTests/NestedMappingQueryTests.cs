using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;

using LiteDB.Generated;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests;

/// <summary>Expressions over nested entities and collections on generated collections.</summary>
[TestClass]
public sealed class NestedMappingQueryTests
{
    private static LiteDatabase Open()
    {
        var mapper = new BsonMapper();
        LiteDbGeneratedMappings.Register(mapper);
        var database = new LiteDatabase(new MemoryStream(), mapper);
        var orders = database.GetGeneratedCollection<NestedOrder>("orders");
        for (var id = 1; id <= 6; id++)
        {
            orders.Insert(new NestedOrder
            {
                Id = id,
                Home = id == 6 ? null : new NestedAddress { Id = id, City = "city " + id % 2, Country = "AT" },
                Lines = Enumerable.Range(1, id).Select(number => new NestedOrder.Line { Sku = "sku " + number, Quantity = number }).ToList(),
                Places = new() { ["a"] = new NestedAddress { City = "place " + id } }
            });
        }
        database.GetGeneratedCollection<AnnotatedOwnerRecord>("owners").Insert(new AnnotatedOwnerRecord
        {
            Id = 1, Child = new AnnotatedChildRecord { Id = 3, Name = "child", BaseText = "base" }, Children = [new AnnotatedChildRecord { Id = 4 }]
        });
        return database;
    }

    [TestMethod]
    public void NestedMembers_TranslateLikeForARuntimeMappedCollection()
    {
        using var database = Open();
        var home = new NestedAddress { Id = 3, City = "city 1", Country = "AT" };
        var generated = database.GetGeneratedCollection<NestedOrder>("orders");
        var runtime = database.GetCollection<NestedOrder>("orders");
        foreach (var (filter, count) in new (Expression<Func<NestedOrder, bool>>, int)[]
        {
            (order => order.Home!.City == "city 1", 3),
            (order => order.Home!.Id > 3, 2),
            (order => order.Home!.Label == "city 0/AT", 2),
            (order => order.Home == home, 1),
            (order => order.Home == null, 1),
            (order => order.Lines!.Any(line => line.Quantity == 4), 3),
            (order => order.Lines![0].Sku == "sku 1", 6),
            (order => order.Lines!.Count > 4, 2),
            (order => order.Places!["a"]!.City == "place 2", 1)
        })
        {
            Assert.AreEqual(count, runtime.Count(filter), filter.ToString());
            Assert.AreEqual(count, generated.Count(filter), filter.ToString());
            Assert.AreEqual(count, generated.Find(filter).Count(), filter.ToString());
        }

        generated.EnsureIndex(order => order.Home!.City);
        Assert.AreEqual(3, generated.Find(order => order.Home!.City == "city 1").Count());
        Assert.AreEqual(6, generated.Query().OrderByDescending(order => order.Home!.Id).ToEnumerable().Count());
    }

    /// <summary>A collection translates a query once and then only converts the captured values.</summary>
    [TestMethod]
    public void RepeatedQuery_UsesTheCurrentNestedValues()
    {
        using var database = Open();
        var generated = database.GetGeneratedCollection<NestedOrder>("orders");
        var runtime = database.GetCollection<NestedOrder>("orders");
        NestedAddress? home = null;
        List<NestedOrder.Line>? lines = null;
        Dictionary<string, NestedAddress?>? places = null;
        for (var id = 1; id <= 7; id++)
        {
            home = id == 6 ? null : new NestedAddress { Id = id, City = "city " + id % 2, Country = "AT" };
            lines = Enumerable.Range(1, id).Select(number => new NestedOrder.Line { Sku = "sku " + number, Quantity = number }).ToList();
            places = new() { ["a"] = new NestedAddress { City = "place " + id } };
            foreach (var filter in new Expression<Func<NestedOrder, bool>>[] { order => order.Home == home, order => order.Lines == lines, order => order.Places == places })
            {
                Assert.AreEqual(id == 7 ? 0 : 1, runtime.Count(filter), filter.ToString());
                Assert.AreEqual(id == 7 ? 0 : 1, generated.Count(filter), filter.ToString());
            }
        }

        home = new NestedDerivedAddress();
        Assert.ThrowsException<NotSupportedException>(() => generated.Count(order => order.Home == home));
    }

    [TestMethod]
    public void NestedInitializers_UpdateLikeForARuntimeMappedCollection()
    {
        static string Update(LiteDatabase database, ILiteCollection<NestedOrder> orders)
        {
            Assert.AreEqual(1, orders.UpdateMany(order => new NestedOrder { Name = order.Home!.City, Home = new NestedAddress { City = "new", Id = order.Id + 1 } }, order => order.Id == 1));
            var numbers = new List<NestedOrder.Line> { new() { Sku = "captured", Quantity = 8 } };
            Assert.AreEqual(1, orders.UpdateMany(order => new NestedOrder { Lines = numbers }, order => order.Id == 2));
            return string.Join("\n", database.GetCollection("orders").Find("_id <= 2").Select(document => document.ToString()));
        }

        using var runtime = Open();
        using var generated = Open();
        var expected = Update(runtime, runtime.GetCollection<NestedOrder>("orders"));
        Assert.AreEqual(expected, Update(generated, generated.GetGeneratedCollection<NestedOrder>("orders")));
        StringAssert.Contains(expected, "captured");
    }

    [TestMethod]
    public void NestedEntity_CanBeSelected()
    {
        using var database = Open();
        var owners = database.GetGeneratedCollection<AnnotatedOwnerRecord>("owners");
        var child = owners.Query().Select(owner => owner.Child).Single();
        Assert.AreEqual("child base 3", child!.Name + " " + child.BaseText + " " + child.Id);

        var orders = database.GetGeneratedCollection<NestedOrder>("orders");
        Assert.AreEqual("city 1", orders.Query().Where(order => order.Id == 1).Select(order => order.Home!.City).Single());
        // The projection type must be exact, like the type of a generated collection.
        StringAssert.Contains(Assert.ThrowsException<InvalidOperationException>(() => orders.Query().Select(order => order.Home)).Message, "sealed");
    }

    [TestMethod]
    public void SealedNestedEntity_ThatIsNull_IsSelectedAsNull()
    {
        using var database = Open();
        var nodes = database.GetGeneratedCollection<NodeRecord>("nodes");
        nodes.Insert(new NodeRecord { Id = 1, Next = new NodeRecord { Id = 2, Name = "next" } });
        nodes.Insert(new NodeRecord { Id = 3 });
        CollectionAssert.AreEqual(new[] { "next", null }, nodes.Query().OrderBy(node => node.Id).Select(node => node.Next).ToArray().Select(node => node?.Name).ToArray());
        Assert.IsNull(nodes.Query().Where(node => node.Id == 3).Select(node => node.Next).Single());
        Assert.IsNull(nodes.Query().Where(node => node.Id == 3).Select(node => node.Next).ToList()[0]);
        CollectionAssert.AreEqual(new[] { "next", null },
            database.GetCollection<NodeRecord>("nodes").Query().OrderBy(node => node.Id).Select(node => node.Next).ToArray().Select(node => node?.Name).ToArray());
    }

    [TestMethod]
    public void AnnotatedNestedEntity_IsComparedInItsNestedForm()
    {
        using var database = Open();
        var child = new AnnotatedChildRecord { Id = 3, Name = "child", BaseText = "base" };
        Assert.AreEqual(1, database.GetGeneratedCollection<AnnotatedOwnerRecord>("owners").Count(owner => owner.Child == child));
        Assert.AreEqual(1, database.GetCollection<AnnotatedOwnerRecord>("owners").Count(owner => owner.Child == child));
    }

    /// <summary>A computed member is stored in the entities that others hold, but not in those of the collection itself.</summary>
    [TestMethod]
    public void ComputedMember_CanBeUsedWhereItIsStored()
    {
        using var database = Open();
        Assert.AreEqual(1, database.GetGeneratedCollection<AnnotatedOwnerRecord>("owners").Count(owner => owner.Child!.Computed == "computed child"));
        Assert.AreEqual(1, database.GetGeneratedCollection<AnnotatedOwnerRecord>("owners").Count(owner => owner.Children!.Any(child => child.Computed == "computed")));

        var records = database.GetGeneratedCollection<LabeledRecord>("labeled");
        records.Insert(new LabeledRecord { Id = 1, Name = "a", Next = new LabeledRecord { Name = "b", Next = new LabeledRecord { Name = "c" } }, Children = [new LabeledRecord { Name = "d" }] });
        Assert.IsFalse(database.GetCollection("labeled").FindById(1).ContainsKey("Label"));
        Assert.AreEqual(1, records.Count(record => record.Next!.Label == "label b"));
        Assert.AreEqual(1, records.Count(record => record.Next!.Next!.Label == "label c"));
        Assert.AreEqual(1, records.Count(record => record.Children![0].Label == "label d"));
        Assert.AreEqual("label b", records.Query().Select(record => record.Next!.Label).Single());
        StringAssert.Contains(Assert.ThrowsException<NotSupportedException>(() => records.Count(record => record.Label == "label a")).Message, "Label");
        StringAssert.Contains(Assert.ThrowsException<NotSupportedException>(() => records.Query().GroupBy(record => record.Id).Select(group => group.Count(record => record.Label == "")).ToList()).Message, "Label");
    }

    [TestMethod]
    public void CapturedDictionary_WithKeysThatAreTheSameField_IsRefused()
    {
        using var database = Open();
        var counts = new Dictionary<string, int> { ["a"] = 1, ["A"] = 2 };
        foreach (var rows in new[] { database.GetCollection<CollectionShapesRecord>("rows"), database.GetGeneratedCollection<CollectionShapesRecord>("rows") })
        {
            StringAssert.Contains(Assert.ThrowsException<NotSupportedException>(() => rows.Count(row => row.Counts == counts)).Message, "same BSON field name 'A'");
        }
    }

    [TestMethod]
    public void NestedType_HasNoGeneratedCollectionOfItsOwn()
    {
        using var database = Open();
        StringAssert.Contains(Assert.ThrowsException<InvalidOperationException>(() => database.GetGeneratedCollection<NestedAddress>("addresses")).Message,
            typeof(NestedAddress).FullName);
    }

    [TestMethod]
    public void NestedMap_CanBeRegisteredBySeveralAssemblies()
    {
        var mapper = new BsonMapper();
        LiteDbGeneratedMappings.Register(mapper);
        var ignored = new GeneratedEntityMap<NestedAddress>((_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException());
        mapper.RegisterGeneratedNestedMap(new EntityMapper(typeof(NestedAddress)), ignored);
        Assert.ThrowsException<ArgumentNullException>(() => mapper.RegisterGeneratedNestedMap(null!, ignored));
        Assert.ThrowsException<ArgumentNullException>(() => mapper.RegisterGeneratedNestedMap<NestedAddress>(new EntityMapper(typeof(NestedAddress)), null!));

        using var database = new LiteDatabase(new MemoryStream(), mapper);
        var orders = database.GetGeneratedCollection<NestedOrder>("orders");
        orders.Insert(new NestedOrder { Id = 1, Home = new NestedAddress { City = "x" } });
        var home = new NestedAddress { City = "x" };
        Assert.AreEqual(1, orders.Count(order => order.Home == home && order.Home!.City == "x"));
    }
}
