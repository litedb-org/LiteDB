using System;
using System.Collections.Generic;
using System.IO;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static LiteDB.AotTests.SourceGeneratedMappingTestHelper;

namespace LiteDB.AotTests;

/// <summary>When a cleanup fails after a first error, a generated collection throws the first one, too (#2803).</summary>
[TestClass]
public sealed class GeneratedCollectionFirstErrorTests
{
    [DataTestMethod]
    [DataRow("insert")]
    [DataRow("upsert")]
    [DataRow("update")]
    [DataRow("bulk")]
    public void FailedEndOfTheInput_DoesNotHideWhyAnEntityCouldNotBeConverted(string statement)
    {
        using var database = new LiteDatabase(new MemoryStream(), CreateGeneratedMapper());
        var collection = database.GetGeneratedCollection<GeneratedScalarRecord>("rows");
        collection.Insert(new GeneratedScalarRecord { Id = 1 });
        var release = new InvalidOperationException("injected failure of the source");

        IEnumerable<GeneratedScalarRecord> Input()
        {
            // An entity that cannot be converted.
            try { yield return null; }
            finally { throw release; }
        }

        Exception failure = null;
        try
        {
            switch (statement)
            {
                case "insert": collection.Insert(Input()); break;
                case "upsert": collection.Upsert(Input()); break;
                case "update": collection.Update(Input()); break;
#pragma warning disable CS0618
                default: collection.InsertBulk(Input(), 1); break;
#pragma warning restore CS0618
            }
        }
        catch (Exception error) { failure = error; }

        Assert.IsNotNull(failure);
        Assert.AreNotSame(release, failure);
        Assert.AreSame(release, failure.Data["LiteDB.InputRelease"]);
        Assert.AreEqual(1, collection.Count());
    }

    [TestMethod]
    public void FailedEndOfAQuery_DoesNotHideWhyADocumentCouldNotBeRead()
    {
        var release = new InvalidOperationException("injected release failure");
        var engine = new RecordingEngine { Reader = new FailingReader(new BsonDocument { ["_id"] = 1, ["Score"] = "text" }, release) };
        using var database = new LiteDatabase(engine, CreateGeneratedMapper(), false);
        var collection = database.GetGeneratedCollection<GeneratedScalarRecord>("rows");

        Exception failure = null;
        try { collection.FindById(1); }
        catch (Exception error) { failure = error; }

        Assert.IsNotNull(failure);
        Assert.AreNotSame(release, failure);
        Assert.AreSame(release, failure.Data["LiteDB.QueryRelease"]);
    }

    private sealed class FailingReader : IBsonDataReader
    {
        private readonly Exception _release;
        private bool _read;

        internal FailingReader(BsonDocument row, Exception release)
        {
            Current = row;
            _release = release;
        }

        public BsonValue Current { get; }
        public BsonValue this[string field] => Current[field];
        public string Collection => "rows";
        public bool HasValues => true;
        public bool Read() => !_read && (_read = true);
        public void Dispose() => throw _release;
    }
}
