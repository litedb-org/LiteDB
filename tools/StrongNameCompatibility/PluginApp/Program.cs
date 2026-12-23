using System.Linq;
using LiteDB;
using PluginLibrary;

/// <summary>An application on LiteDB v6 that also uses a signed library compiled against LiteDB 5.0.21.</summary>
internal static class Program
{
    private static int Main() => LoadedLibrary.Run(Check);

    private static void Check(string file)
    {
        var compiled = PluginStore.CompiledAgainst().Single();
        LoadedLibrary.Require(compiled.StartsWith("LiteDB, Version=5.0.21.0,"), "the library references " + compiled);
        UseLibrary(file);
    }

    private static void UseLibrary(string file)
    {
        using (var db = new LiteDatabase(file))
        {
            var store = new PluginStore(db);
            store.Add("a");
            LoadedLibrary.Require(store.Add("b") == 2, "the library inserts");
            LoadedLibrary.Require(string.Join(",", store.FindByName("b")) == "b", "the library finds by index");
            LoadedLibrary.Require(db.GetCollection("jobs").FindById(1)["Name"].AsString == "a", "the application reads the same data");
        }
    }
}
