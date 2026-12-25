using System.Linq;
using LiteDB;

/// <summary>A signed .NET Framework application that references LiteDB v6 directly.</summary>
internal static class Program
{
    private static int Main() => LoadedLibrary.Run(Check);

    private static void Check(string file)
    {
        LoadedLibrary.Require(typeof(Program).Assembly.GetName().GetPublicKeyToken().Length == 8, "the application is signed");

        using (var db = new LiteDatabase(file))
        {
            var items = db.GetCollection<Item>("items");
            items.EnsureIndex(x => x.Name);
            items.Insert(new Item { Name = "a" });
            items.Insert(new Item { Name = "b" });
        }

        using (var db = new LiteDatabase(file))
        {
            var found = db.GetCollection<Item>("items").Find(x => x.Name == "b").Single();
            LoadedLibrary.Require(found.Id == 2, "insert and find work after a reopen");
        }
    }
}

public sealed class Item
{
    public int Id { get; set; }
    public string Name { get; set; }
}
