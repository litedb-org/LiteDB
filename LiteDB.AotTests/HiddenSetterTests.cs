using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;

using LiteDB.Generated;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests;

/// <summary>
/// Setters of another assembly that the compiler does not show, against the runtime mapper. If the constructor changes
/// a value, they decide what an entity has after it is read, and so what the next update stores.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class HiddenSetterTests
{
    private static HiddenSetterPart CreatePart(int number) => new("name", "secret", number, number, "log", number == 0 ? null : [number]);

    [TestMethod]
    public void HiddenSetters_AreCalledLikeByTheRuntimeMapper()
    {
        NestedMappingTests.Compare(static () => new[]
        {
            new HiddenSetterRecord { Id = 1 },
            new HiddenSetterRecord { Id = 2, Part = CreatePart(0), Parts = [] },
            new HiddenSetterRecord { Id = 3, Part = new HiddenSetterPart(null, null, 0, 0, null, null), Parts = [CreatePart(1), CreatePart(2)] }
        });
        ConstructedMappingTests.AssertEveryFieldMissingAndNull<HiddenSetterRecord>(new BsonDocument
        {
            ["Part"] = new BsonDocument { ["Name"] = "n", ["Password"] = "p", ["Ignored"] = 1, ["Increased"] = 2, ["Logged"] = "l", ["Numbers"] = new BsonArray { 3 } }
        });
    }

    [TestMethod]
    public void EntityThatIsReadAndUpdated_KeepsItsValues()
    {
        using var database = ConstructedMappingTests.Open();
        var rows = database.GetGeneratedCollection<HiddenSetterRecord>("rows");
        rows.Insert(new HiddenSetterRecord { Id = 1, Part = CreatePart(1) });
        for (var round = 0; round < 3; round++)
        {
            var record = rows.FindById(1);
            record.Part!.Rename("name" + round);
            HiddenSetterPart.SetterCalls = 0;
            rows.Update(record);
            Assert.AreEqual(0, HiddenSetterPart.SetterCalls);
            rows.FindById(1);
            Assert.AreEqual(1, HiddenSetterPart.SetterCalls);
        }

        // Only the property without a setter has what the constructor made of it, and that again and again.
        Assert.AreEqual("""{"_id":1,"Part":{"Name":"name2","Password":"hash of secret","Ignored":0,"Increased":5,"Logged":"log!","Numbers":[1]}}""",
            database.GetCollection("rows").FindById(1).ToString());
    }

    /// <summary>A missing setter gives the same exception, which must not hide the one of the setter.</summary>
    [TestMethod]
    public void ExceptionOfAHiddenSetter_ReachesTheCallerUnchanged()
    {
        using var database = ConstructedMappingTests.Open();
        database.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1, ["Part"] = new BsonDocument { ["Number"] = 3 } });
        ThrowingSetterPart.SetterCalls = 0;
        for (var calls = 1; calls < 4; calls++)
        {
            var error = Assert.ThrowsException<MissingMethodException>(() => database.GetGeneratedCollection<ThrowingSetterRecord>("rows").FindById(1));
            Assert.AreEqual("from the setter for 3", error.Message);
            Assert.AreEqual(calls, ThrowingSetterPart.SetterCalls);
        }

        var wrapped = Assert.ThrowsException<LiteException>(() => database.GetCollection<ThrowingSetterRecord>("rows").FindById(1));
        Assert.AreEqual("from the setter for 3", wrapped.InnerException!.Message, "The runtime mapper calls the setter too.");
    }

    [TestMethod]
    public void MissingSetter_IsLookedForOnce()
    {
        using var database = ConstructedMappingTests.Open();
        var rows = database.GetGeneratedCollection<HiddenSetterRecord>("rows");
        rows.Insert(Enumerable.Range(1, 50).Select(static id => new HiddenSetterRecord { Id = id, Part = CreatePart(id) }));
        rows.FindById(1);
        CollectionAssert.Contains(typeof(LiteDbGeneratedMappings).GetMethods(BindingFlags.NonPublic | BindingFlags.Static).Select(static method => method.Name.Split('_').Last()).ToArray(),
            nameof(HiddenSetterPart.Increased), "This test needs a reference assembly, which does not tell that the setter is missing.");
        LiteDbGeneratedMappings.Register(new BsonMapper());
        var thread = Environment.CurrentManagedThreadId;
        var exceptions = 0;
        void Count(object? sender, FirstChanceExceptionEventArgs arguments) => exceptions += Environment.CurrentManagedThreadId == thread ? 1 : 0;
        AppDomain.CurrentDomain.FirstChanceException += Count;
        HiddenSetterPart.GetterCalls = 0;
        try
        {
            Assert.AreEqual(50, rows.FindAll().Count(static row => row.Part!.Increased == row.Id + 2));
            LiteDbGeneratedMappings.Register(new BsonMapper());
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= Count; }
        Assert.AreEqual(0, exceptions);
        Assert.AreEqual(50, HiddenSetterPart.GetterCalls, "Only this test asks for the value: without a setter there is nothing to compare.");
    }

    [TestMethod]
    public void GeneratedId_IsAssignedIfThereIsAHiddenSetter()
    {
        using var database = ConstructedMappingTests.Open();
        foreach (var collection in new[] { database.GetCollection<HiddenIdSetterRecord>("runtime"), database.GetGeneratedCollection<HiddenIdSetterRecord>("generated") })
        {
            var records = Enumerable.Range(0, 4).Select(static _ => new HiddenIdSetterRecord(0) { Text = "a" }).ToArray();
            Assert.AreEqual(1, collection.Insert(records[0]).AsInt32);
            Assert.AreEqual(1, collection.Insert(records.Skip(1).Take(1)));
            Assert.IsTrue(collection.Upsert(records[2]));
            Assert.AreEqual(1, collection.Upsert(records.Skip(3)));
            CollectionAssert.AreEqual(new[] { 1, 2, 3, 4 }, records.Select(static record => record.Id).ToArray());
            CollectionAssert.AreEqual(new[] { 1, 2, 3, 4 }, collection.FindAll().Select(static record => record.Id).ToArray());
        }

        foreach (var collection in new[] { database.GetCollection<NoIdSetterRecord>("none"), database.GetGeneratedCollection<NoIdSetterRecord>("none") })
        {
            var record = new NoIdSetterRecord(0);
            foreach (var insert in new Action[] { () => collection.Insert(record), () => collection.Insert(new List<NoIdSetterRecord> { record }), () => collection.Upsert(record) })
            {
                var error = Assert.ThrowsException<LiteException>(insert);
                Assert.AreEqual(LiteException.PROPERTY_READ_WRITE, error.ErrorCode);
                StringAssert.Contains(error.Message, "'Id'");
            }

            Assert.AreEqual(0, collection.Count());
        }
    }
}
