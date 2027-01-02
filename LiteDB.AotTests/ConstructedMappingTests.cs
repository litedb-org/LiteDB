using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using LiteDB.Engine;
using LiteDB.Generated;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests;

/// <summary>Entities that need a constructor, an init-only property or a non-public setter, against the runtime mapper.</summary>
[TestClass]
public sealed class ConstructedMappingTests
{
    private static readonly DateTimeOffset Time = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static IEnumerable<PositionalRecord> Positional()
    {
        yield return new PositionalRecord(1, null, null, null, null);
        yield return new PositionalRecord(2, " text ", 1.5, ["", " a ", null], new ConstructedPoint(1, 2)) { Extra = null, Points = [] };
        yield return new PositionalRecord(3, "", double.NaN, [], new ConstructedPoint(3, long.MaxValue, "") { Path = null }, (GeneratedScalarState)77)
        {
            Extra = " ", Points = new() { ["a"] = new ConstructedPoint(5, 6, null) { Path = [] }, ["b"] = null! }
        };
    }

    private static IEnumerable<InitialValuesRecord> InitialValues()
    {
        yield return new InitialValuesRecord { Id = 1, Name = "a", Number = 1, Ignored = "" };
        yield return new InitialValuesRecord { Id = 2, Name = null, Number = 0, Ignored = "", Time = null, Numbers = null, Texts = null, Part = null }.Hide(null);
        yield return new InitialValuesRecord
        {
            Id = 3, Name = " b ", Number = 3, Ignored = "x", Time = Time, Numbers = [3, 4], Texts = ["", null, " c "],
            Part = new InitialValuesPart { Text = null, Count = null, Amount = 7, Shared = 0 }
        }.Hide(" d ");
    }

    private static IEnumerable<LoggedRecord> Logged()
    {
        yield return new LoggedRecord(1, null, null, null, null) { IsReadable = true };
        yield return new LoggedRecord(2, "a", "b", [1, 2], "c") { IsReadable = true, Plain = 4, Late = 5 };
    }

    [TestMethod]
    public void PositionalRecords_AreStoredAndReadLikeByTheRuntimeMapper() => NestedMappingTests.Compare(Positional);

    [TestMethod]
    public void InitOnlyAndRequiredMembers_AreStoredAndReadLikeByTheRuntimeMapper() => NestedMappingTests.Compare(InitialValues);

    /// <summary>The compared texts include which arguments the constructor got and which setters ran after it.</summary>
    [TestMethod]
    public void SettersAfterAConstructor_RunLikeForTheRuntimeMapper()
    {
        NestedMappingTests.Compare(Logged);

        using var database = Open();
        database.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1, ["Changed"] = "b", ["Copied"] = new BsonArray { 1 }, ["Faithful"] = "a", ["Unreadable"] = "c", ["Plain"] = 3, ["Late"] = 4 });
        Assert.AreEqual("ctor(1,a,b,1,c) Plain=3 Unreadable=c Copied=1 Late=4 Changed=b", Read<LoggedRecord>(database, 1).Log);
        database.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2, ["Changed"] = BsonValue.Null, ["Faithful"] = BsonValue.Null });
        Assert.AreEqual("ctor(2,,,,) Changed=", Read<LoggedRecord>(database, 2).Log);

        // One of the copies is equal to the argument.
        database.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 3, ["Place"] = new BsonDocument { ["X"] = 1 }, ["Part"] = new BsonDocument { ["Text"] = "a" } });
        Assert.AreEqual(" Part", Read<HeldEntityRecord>(database, 3).Log);
    }

    [TestMethod]
    public void Arguments_AreReadInTheOrderOfTheParameters()
    {
        using var database = Open();
        BsonDocument Part(string name) => new() { ["Name"] = name };
        database.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1, ["First"] = Part("first"), ["Second"] = Part("second"), ["Third"] = Part("third") });
        try
        {
            ArgumentOrderRecord.Part.Created = [];
            Assert.AreEqual("third", Read<ArgumentOrderRecord>(database, 1).Third!.Name);

            // Read by the runtime mapper, the generated mapper, and the generated mapper through a document.
            CollectionAssert.AreEqual(Enumerable.Repeat(new[] { "third", "first", "second" }, 3).SelectMany(names => names).ToArray(), ArgumentOrderRecord.Part.Created);
        }
        finally
        {
            ArgumentOrderRecord.Part.Created = null;
        }
    }

    [TestMethod]
    public void MissingAndNullFields_AreReadLikeByTheRuntimeMapper()
    {
        var part = new BsonDocument { ["Text"] = "a", ["Count"] = 2, ["Amount"] = 3m, ["BaseText"] = "b", ["Shared"] = 4L };
        var point = new BsonDocument { ["X"] = 1, ["Y"] = 2L, ["text"] = "b", ["Path"] = new BsonArray { 1 } };
        AssertEveryFieldMissingAndNull<InitialValuesRecord>(new BsonDocument
        {
            ["Name"] = "n", ["Number"] = 1, ["Time"] = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), ["Numbers"] = new BsonArray { 5 }, ["Texts"] = new BsonArray { "t" },
            ["Hidden"] = "h", ["Part"] = part
        });
        AssertEveryFieldMissingAndNull<InheritedInitialValuesRecord>(new BsonDocument { ["BaseText"] = "x", ["Shared"] = 3L, ["Label"] = "l" });
        AssertEveryFieldMissingAndNull<PositionalRecord>(new BsonDocument
        {
            ["Name"] = "n", ["Score"] = 1.5, ["Tags"] = new BsonArray { "t" }, ["Place"] = point, ["State"] = "Ready", ["Extra"] = "e", ["Points"] = new BsonDocument { ["a"] = point }
        });
        AssertEveryFieldMissingAndNull<ImmutableRecord>(new BsonDocument
        {
            ["Name"] = "n", ["k"] = "k", ["Length"] = 4, ["Part"] = new BsonDocument { ["Number"] = 5, ["Items"] = new BsonArray { 6 } }
        });

        using var database = Open();
        database.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
        var initial = Read<InitialValuesRecord>(database, 1);
        Assert.AreEqual("name", initial.Name, "A required member that is not stored keeps its initial value.");
        Assert.AreEqual(5, initial.Number);
        Assert.AreEqual(9, Read<InheritedInitialValuesRecord>(database, 1).Shared);
        var positional = Read<PositionalRecord>(database, 1);
        Assert.AreEqual(default, positional.State, "The default of the parameter is not used.");
        Assert.AreEqual("extra", positional.Extra);
    }

    [TestMethod]
    public void Constructors_AreChosenLikeByTheRuntimeMapper()
    {
        var fields = new BsonDocument
        {
            ["_id"] = 1, ["X"] = 2, ["S"] = "s", ["Stored"] = 3, ["a"] = 4, ["z"] = 5, ["Numbers"] = new BsonArray { 1 }, ["N"] = 7, ["Day"] = "Tuesday",
            ["List"] = new BsonArray { 1 }, ["Key"] = new Guid(4, 5, 6, new byte[8]), ["Other"] = new BsonDocument { ["X"] = 8 }, ["Hidden"] = 9, ["Field"] = 10,
            ["Texts"] = new BsonArray { "t" }, ["Values"] = new BsonDocument { ["v"] = 1 }
        };
        using var database = Open();
        var rows = database.GetCollection("rows");
        foreach (var member in typeof(ConstructorChoices).GetProperties().Where(property => property.Name != "Id"))
        {
            foreach (var missing in fields.Keys.Append(""))
            {
                var entity = new BsonDocument(fields.ToDictionary(field => field.Key, field => field.Value));
                entity.Remove(missing);
                rows.Upsert(new BsonDocument { ["_id"] = 1, [member.Name] = entity });
                var choices = Read<ConstructorChoices>(database, 1);
                Assert.IsNotNull(member.GetValue(choices));
            }

            rows.Upsert(new BsonDocument { ["_id"] = 1, [member.Name] = new BsonDocument() });
            Read<ConstructorChoices>(database, 1);
        }

        // The names are not all the same: the comparison would not notice a member that says nothing.
        rows.Upsert(new BsonDocument { ["_id"] = 1, ["F"] = fields, ["O"] = fields, ["K"] = fields, ["W"] = fields, ["DerivedMarked"] = fields, ["Obsolete"] = fields });
        var read = Read<ConstructorChoices>(database, 1);
        Assert.AreEqual("x a5 private first x x", string.Join(' ', read.F!.Used, read.O!.Used, read.K!.Used, read.W!.Used, read.DerivedMarked!.Used, read.Obsolete!.Used));
    }

    [TestMethod]
    public void AnnotatedTypes_StoreAComputedMemberOnlyForTheConstructor()
    {
        using var database = Open();
        database.GetGeneratedCollection<ComputedParameterRecord>("rows").Insert(new ComputedParameterRecord { Id = 2, Text = "a" });
        Assert.AreEqual("""{"_id":2,"Text":"a","Computed":"a"}""", database.GetCollection("rows").FindById(2).ToString());
        Assert.AreEqual("computed a", Read<ComputedParameterRecord>(database, 2).Used);
        database.GetCollection("rows").DeleteAll();

        var inherited = database.GetGeneratedCollection<InheritedInitialValuesRecord>("inherited");
        inherited.Insert(new InheritedInitialValuesRecord(1, "l") { Shared = 2 });
        Assert.AreEqual("""{"_id":1,"BaseText":"base","Shared":{"$numberLong":"2"},"Label":"l/base"}""", database.GetCollection("inherited").FindAll().Single().ToString());

        var marked = database.GetGeneratedCollection<MarkedConstructorRecord>("rows");
        marked.Insert(new MarkedConstructorRecord { Id = 1 });
        Assert.AreEqual("""{"_id":1,"Text":"initial"}""", database.GetCollection("rows").FindAll().Single().ToString());
        Assert.AreEqual("marked", Read<MarkedConstructorRecord>(database, 1).Used);
    }

    [TestMethod]
    public void GeneratedIds_AreAssignedWithoutAPublicSetter()
    {
        using var database = Open();
        var positional = new PositionalRecord(0, "a", null, null, null);
        Assert.AreEqual(1, database.GetGeneratedCollection<PositionalRecord>("positional").Insert(positional).AsInt32);
        Assert.AreEqual(1, positional.Id);

        var initial = InitialValues().Take(1).Select(_ => new InitialValuesRecord { Name = "a", Number = 1, Ignored = "" }).ToArray();
        database.GetGeneratedCollection<InitialValuesRecord>("initial").Insert(initial);
        Assert.AreEqual(1, initial[0].Id);
        Assert.IsTrue(database.GetGeneratedCollection<InitialValuesRecord>("initial").Upsert(new InitialValuesRecord { Name = "b", Number = 1, Ignored = "" }));

        // Without a setter there is no way to give the caller the ID, so both mappers refuse.
        var immutable = new ImmutableRecord("a", 0, "k", 1, null);
        foreach (var collection in new[] { database.GetGeneratedCollection<ImmutableRecord>("immutable"), database.GetCollection<ImmutableRecord>("immutable") })
        {
            foreach (var insert in new Action[] { () => collection.Insert(immutable), () => collection.Insert([immutable]), () => collection.Upsert(immutable) })
            {
                var error = Assert.ThrowsException<LiteException>(insert);
                Assert.AreEqual(LiteException.PROPERTY_READ_WRITE, error.ErrorCode);
                StringAssert.Contains(error.Message, "'Id'");
            }
            Assert.AreEqual(0, collection.Count());
        }

        var generated = database.GetGeneratedCollection<ImmutableRecord>("immutable");
        generated.Insert(new ImmutableRecord("a", 7, "k", 1, new ImmutablePart(3, [4])));
        generated.Update(new ImmutableRecord("b", 7, "k", 2, new ImmutablePart(3, [4])));
        Assert.AreEqual("""{"_id":7,"Name":"B","k":"k","Length":2,"Part":{"Number":3,"Items":[4],"Stored":4}}""",
            database.GetCollection("immutable").FindAll().Single().ToString());
        Assert.AreEqual("B", generated.FindOne(record => record.Key == "k" && record.Part!.Number == 3).Name);
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ExceptionOfAConstructor_ReachesTheCallerUnchanged(bool throughDocuments)
    {
        using var database = Open(throughDocuments);
        var logged = database.GetGeneratedCollection<LoggedRecord>("logged");
        logged.Insert(Enumerable.Range(1, 5).Select(id => new LoggedRecord(id, "a" + id, null, null, null) { IsReadable = true }));
        database.GetCollection("owners").Insert(new BsonDocument { ["_id"] = 1, ["Name"] = "b" });
        var owners = database.GetGeneratedCollection<LoggedOwnerRecord>("owners");

        // It looks like an error of the engine, which would close the database if it came from there.
        var failure = new LiteException(LiteException.INVALID_DATAFILE_STATE, "looks like damage");
        try
        {
            LoggedRecord.OnCreate = record => { if (record.Id == 3) throw failure; };
            LoggedOwnerRecord.OnCreate = () => throw failure;
            Assert.AreSame(failure, Assert.ThrowsException<LiteException>(() => logged.FindById(3)));
            Assert.AreSame(failure, Assert.ThrowsException<LiteException>(() => logged.FindAll().ToArray()));
            Assert.AreSame(failure, Assert.ThrowsException<LiteException>(() => owners.FindById(1)));

            // A constructor can use the database and the query that is creating its entity.
            using var query = logged.FindAll().GetEnumerator();
            var others = new List<string?>();
            var isNested = false;
            void Use()
            {
                if (isNested) return;
                isNested = true;
                others.Add(logged.FindById(4).Faithful);
                logged.Upsert(new LoggedRecord(6, "new", null, null, null) { IsReadable = true });
                isNested = false;
            }
            LoggedRecord.OnCreate = _ => Use();
            LoggedOwnerRecord.OnCreate = Use;
            Assert.AreEqual("a2", logged.FindById(2).Faithful);
            Assert.AreEqual("b", owners.FindById(1).Name);
            CollectionAssert.AreEqual(new[] { "a4", "a4" }, others);
        }
        finally
        {
            LoggedRecord.OnCreate = null;
            LoggedOwnerRecord.OnCreate = null;
        }

        Assert.AreEqual(6, logged.FindAll().Count());
        Assert.AreEqual("a3", logged.FindById(3).Faithful);
    }

    [TestMethod]
    public void EmittedReads_OfRecordsBuildNoDocuments()
    {
        static long Measure(bool throughDocuments)
        {
            using var database = Open(throughDocuments);
            var records = database.GetGeneratedCollection<PositionalRecord>("rows");
            records.Insert(Enumerable.Range(1, 200).Select(id => new PositionalRecord(id, "name", 1.5, null, new ConstructedPoint(1, 2, null) { Path = null }, GeneratedScalarState.Ready) { Extra = null }));
            void Run() => Assert.AreEqual(200, records.FindAll().Sum(record => record.Place!.X));
            for (var i = 0; i < 4; i++) Run(); // caches, lazy state and tiering
            return Tests.ThreadAllocation.Measure(Run) / 200;
        }

        var direct = Measure(throughDocuments: false);
        var documents = Measure(throughDocuments: true);
        Console.WriteLine($"{direct} B per entity directly, {documents} B through documents.");
        Assert.IsTrue(direct < documents / 2, $"{direct} B per entity directly, {documents} B through documents.");
    }

    internal static LiteDatabase Open(bool throughDocuments = false)
    {
        var mapper = new BsonMapper();
        LiteDbGeneratedMappings.Register(mapper);
        var settings = new EngineSettings { DataStream = new MemoryStream(), CompactStorage = CompactStorageMode.Compact };
        if (throughDocuments) settings.ReadTransform = static (_, value) => value;
        return new LiteDatabase(new LiteEngine(settings), mapper);
    }

    /// <summary>Read an entity of the collection "rows" with both mappers, the generated one also through a document.</summary>
    private static T Read<T>(LiteDatabase database, int id)
    {
        var expected = NestedDescription.Of(database.GetCollection<T>("rows").FindById(id));
        var entity = database.GetGeneratedCollection<T>("rows").FindById(id);
        Assert.AreEqual(expected, NestedDescription.Of(entity));

        using var documents = Open(throughDocuments: true);
        documents.GetCollection("rows").Insert(database.GetCollection("rows").FindById(id));
        Assert.AreEqual(expected, NestedDescription.Of(documents.GetGeneratedCollection<T>("rows").FindById(id)));
        return entity;
    }

    internal static void AssertEveryFieldMissingAndNull<T>(BsonDocument document)
    {
        using var database = Open();
        var rows = database.GetCollection("rows");
        document["_id"] = 1;
        foreach (var field in document.Keys.Append("").ToArray())
        {
            foreach (var isNull in new[] { false, true })
            {
                var changed = new BsonDocument(document.ToDictionary(pair => pair.Key, pair => pair.Value));
                if (field is "" or "_id") { }
                else if (isNull) changed[field] = BsonValue.Null;
                else changed.Remove(field);
                rows.Upsert(changed);
                if (isNull && field is "Number" or "Shared" or "State" && changed.TryGetValue(field, out var value) && value.IsNull)
                {
                    // The runtime mapper fails with a null reference for a value type. Generated mapping takes a
                    // stored null for a missing field.
                    Assert.ThrowsException<NullReferenceException>(() => database.GetCollection<T>("rows").FindById(1));
                    var actual = NestedDescription.Of(database.GetGeneratedCollection<T>("rows").FindById(1));
                    changed.Remove(field);
                    rows.Upsert(changed);
                    Assert.AreEqual(NestedDescription.Of(Read<T>(database, 1)), actual);
                    continue;
                }

                Read<T>(database, 1);
            }
        }
    }
}
