using System;
using System.IO;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3194_MovedRowsUpdatedAgain;

/// <summary>
/// Repro of LiteDB issue #3194. Exit code 0 means the bug reproduced, which the known-bad LiteDB pinned
/// in the .csproj must do. Exit code 10 means the fixed result was verified, which the fixed source must
/// do; repro.json requires it. An escaping exception exits with 1 and proves neither state.
/// </summary>
internal static class Program
{
    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var context = ReproContext.FromEnvironment();
        var directory = context.SharedDatabaseRoot
            ?? Path.Combine(Path.GetTempPath(), "Issue_3194_MovedRowsUpdatedAgain-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var reproduced = Reproduce(Path.Combine(directory, "repro.db"));
            host.SendResult(reproduced, reproduced ? "REPRODUCED: products were raised more than once" : "FIXED: every product was raised exactly once");
            return reproduced ? 0 : 10;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    /// <summary>
    /// Raises every price up to 100 by 10 % with one Update call fed by a query over the indexed
    /// price. Returns true when a raised product was returned and raised again, false when every
    /// product was raised exactly once. Any other result throws and proves neither state.
    /// </summary>
    private static bool Reproduce(string databasePath)
    {
        // Published development packages require this acknowledgement; source may omit it.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        const int count = 100;
        int updated;

        using (var db = new LiteDatabase(databasePath))
        {
            var products = db.GetCollection<Product>("products");
            products.EnsureIndex(x => x.Price);
            products.Insert(Enumerable.Range(1, count).Select(i => new Product { Id = i, Price = i }));

            updated = products.Update(products.Find(x => x.Price <= 100).Select(p =>
            {
                p.Price *= 1.1;
                p.Raises++;
                return p;
            }));
        }

        using var reopened = new LiteDatabase(databasePath);
        var stored = reopened.GetCollection<Product>("products").FindAll().ToArray();
        if (stored.Length != count || stored.Sum(x => x.Raises) != updated || stored.Any(x => x.Raises == 0))
            throw new InvalidOperationException("Unexpected stored products.");

        Console.WriteLine($"{updated} updates of {count} products; product 50 costs {stored.Single(x => x.Id == 50).Price:0.00}");

        return stored.Any(x => x.Raises > 1);
    }

    public class Product
    {
        public int Id { get; set; }
        public double Price { get; set; }
        public int Raises { get; set; }
    }
}
