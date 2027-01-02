using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using LiteDB.Engine;
using LiteDB.Generated;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests;

/// <summary>Lists of entities that have many members, of which few are stored.</summary>
[TestClass]
public sealed class SparseEntityTests
{
    private static readonly System.Reflection.PropertyInfo[] Texts =
        typeof(WideItemRecord).GetProperties().Where(property => property.PropertyType == typeof(string)).ToArray();

    private static LiteDatabase Open(bool throughDocuments, CompactStorageMode storage = CompactStorageMode.Legacy)
    {
        var mapper = new BsonMapper();
        LiteDbGeneratedMappings.Register(mapper);
        var settings = new EngineSettings { DataStream = new MemoryStream(), CompactStorage = storage };
        if (throughDocuments) settings.ReadTransform = static (_, value) => value;
        return new LiteDatabase(new LiteEngine(settings), mapper);
    }

    [TestMethod]
    public void MembersThatAreNotStored_TakeLittleSpace()
    {
        static long Read(bool throughDocuments)
        {
            using var database = Open(throughDocuments);
            var owners = database.GetGeneratedCollection<WideOwnerRecord>("owners");
            owners.Insert(new WideOwnerRecord { Id = 1, Items = Enumerable.Range(0, 1000).Select(_ => new WideItemRecord { P7 = "x" }).ToList() });
            void Run() => Assert.AreEqual(1000, owners.FindById(1).Items!.Count);
            for (var i = 0; i < 4; i++) Run(); // caches, lazy state and tiering
            return Tests.ThreadAllocation.Measure(Run);
        }

        var direct = Read(throughDocuments: false);
        var documents = Read(throughDocuments: true);
        Console.WriteLine($"{direct} B directly, {documents} B through documents.");
        // Both are mostly the entities themselves. With a place for the value of every member it took 3.3 MB directly.
        Assert.IsTrue(direct < documents * 3 / 2, $"{direct} B directly, {documents} B through documents.");
    }

    [TestMethod]
    public void AnyCombinationOfMembers_IsReadLikeByTheRuntimeMapper()
    {
        var random = new Random(8);
        WideItemRecord Create(int depth)
        {
            var item = new WideItemRecord();
            foreach (var property in Texts.Where(_ => random.Next(8) == 0)) property.SetValue(item, property.Name + random.Next(10));
            if (depth > 0 && random.Next(2) == 0) item.Next = Create(depth - 1);
            if (depth > 0 && random.Next(2) == 0) item.Items = Enumerable.Range(0, random.Next(4)).Select(_ => Create(depth - 1)).ToList();
            return item;
        }

        foreach (var storage in new[] { CompactStorageMode.Legacy, CompactStorageMode.Compact })
        {
            using var database = Open(throughDocuments: false, storage);
            var generated = database.GetGeneratedCollection<WideOwnerRecord>("owners");
            for (var id = 1; id <= 60; id++) generated.Insert(new WideOwnerRecord { Id = id, Items = Enumerable.Range(0, random.Next(5)).Select(_ => Create(3)).ToList() });
            var expected = database.GetCollection<WideOwnerRecord>("owners").FindAll().Select(NestedDescription.Of).ToArray();
            CollectionAssert.AreEqual(expected, generated.FindAll().Select(NestedDescription.Of).ToArray());
            // The first field of the second row must not get a value the first row had there.
            CollectionAssert.AreEqual(expected, Enumerable.Range(1, 60).Select(id => NestedDescription.Of(generated.FindById(id))).ToArray());
        }
    }
}

[BsonSourceGenerated]
public sealed class WideOwnerRecord
{
    public int Id { get; set; }
    public List<WideItemRecord>? Items { get; set; }
}

public sealed class WideItemRecord
{
    public string? P1 { get; set; } public string? P2 { get; set; } public string? P3 { get; set; } public string? P4 { get; set; }
    public string? P5 { get; set; } public string? P6 { get; set; } public string? P7 { get; set; } public string? P8 { get; set; }
    public string? P9 { get; set; } public string? P10 { get; set; } public string? P11 { get; set; } public string? P12 { get; set; }
    public string? P13 { get; set; } public string? P14 { get; set; } public string? P15 { get; set; } public string? P16 { get; set; }
    public string? P17 { get; set; } public string? P18 { get; set; } public string? P19 { get; set; } public string? P20 { get; set; }
    public string? P21 { get; set; } public string? P22 { get; set; } public string? P23 { get; set; } public string? P24 { get; set; }
    public string? P25 { get; set; } public string? P26 { get; set; } public string? P27 { get; set; } public string? P28 { get; set; }
    public string? P29 { get; set; } public string? P30 { get; set; } public string? P31 { get; set; } public string? P32 { get; set; }
    public string? P33 { get; set; } public string? P34 { get; set; } public string? P35 { get; set; } public string? P36 { get; set; }
    public string? P37 { get; set; } public string? P38 { get; set; } public string? P39 { get; set; } public string? P40 { get; set; }
    public WideItemRecord? Next { get; set; }
    public List<WideItemRecord>? Items { get; set; }
}
