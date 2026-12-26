using System;
using System.Collections.Generic;
using System.Linq;

using LiteDB.Generated;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests;

/// <summary>Collections of a transaction handle with the maps the generator emits. LiteDB.Tests compares every operation.</summary>
[TestClass]
public sealed class SourceGeneratedMappingTransactionTests
{
    [TestMethod]
    [DataRow(false, false, false, true)]
    [DataRow(true, true, true, false)]
    [DataRow(true, false, true, true)]
    public void GetGeneratedCollection_OfATransaction_StoresAndReadsLikeRuntimeMapping(bool nulls, bool trim, bool emptyToNull, bool enumAsInteger)
    {
        T Configure<T>(T mapper) where T : BsonMapper
        {
            mapper.SerializeNullValues = nulls;
            mapper.TrimWhitespace = trim;
            mapper.EmptyStringToNull = emptyToNull;
            mapper.EnumAsInteger = enumAsInteger;
            return mapper;
        }

        var generatedMapper = Configure(new ThrowingConversionMapper());
        LiteDbGeneratedMappings.Register(generatedMapper);
        using var generated = new LiteDatabase(":memory:", generatedMapper);
        using var runtime = new LiteDatabase(":memory:", Configure(new BsonMapper()));

        using (var generatedTransaction = generated.BeginTransaction())
        using (var runtimeTransaction = runtime.BeginTransaction())
        {
            Compare(generatedTransaction.GetGeneratedCollection<ScalarCompatibilityRecord>("scalars"), runtimeTransaction.GetCollection<ScalarCompatibilityRecord>("scalars"),
                () => new ScalarCompatibilityRecord { Name = " padded ", State = GeneratedScalarState.Ready, Payload = [1, 2], SignedLong = 5 },
                () => new ScalarCompatibilityRecord { Name = "", NullableInteger = 3, Character = 'x' });
            Compare(generatedTransaction.GetGeneratedCollection<NullableListRecord>("lists"), runtimeTransaction.GetCollection<NullableListRecord>("lists"),
                () => new NullableListRecord { Values = ["a", " b ", "", null!] }, () => new NullableListRecord { Values = [] }, () => new NullableListRecord());
            Assert.AreEqual(0, generated.GetCollection("scalars").Count());
            generatedTransaction.Commit();
            runtimeTransaction.Commit();
        }

        foreach (var name in new[] { "scalars", "lists" })
        {
            var expected = runtime.GetCollection(name).FindAll().ToArray();
            Assert.AreNotEqual(0, expected.Length);
            BsonCompatibilityAssert.AreEqual(new BsonArray(expected), new BsonArray(generated.GetCollection(name).FindAll()));
        }
    }

    private static void Compare<T>(ILiteCollection<T> generated, ILiteCollection<T> runtime, params Func<T>[] create)
    {
        string[] Run(ILiteCollection<T> rows)
        {
            var ids = create.Select(factory => rows.Insert(factory())).ToArray();
            return ids.Select(id => GeneratedReadParityTests.Describe(rows.FindById(id)))
                .Concat(rows.FindAll().Select(GeneratedReadParityTests.Describe)).ToArray();
        }

        CollectionAssert.AreEqual(Run(runtime), Run(generated));
    }
}
