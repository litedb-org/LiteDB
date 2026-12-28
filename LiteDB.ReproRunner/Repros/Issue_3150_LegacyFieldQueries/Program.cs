using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_3150_LegacyFieldQueries;

internal static class Program
{
    private const int Fixed = 2;

    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var context = ReproContext.FromEnvironment();
        var root = context.SharedDatabaseRoot ?? Path.GetTempPath();
        var directory = Path.Combine(root, "Issue_3150_LegacyFieldQueries-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "legacy-fields.db");

        try
        {
            var outcome = Run(databasePath);
            var message = outcome switch
            {
                Outcome.Reproduced => "REPRODUCED: the invariant mapper missed documents stored under Turkish field names.",
                Outcome.Fixed => "FIXED_VERIFIED: migration preserved typed queries and the unique index after reopen.",
                _ => "INCONCLUSIVE: the result did not match either expected state."
            };
            Console.WriteLine(message);
            host.SendResult(outcome == Outcome.Reproduced, message);
            return outcome == Outcome.Reproduced ? 0 : outcome == Outcome.Fixed ? Fixed : 1;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static Outcome Run(string databasePath)
    {
        var mapper = new BsonMapper().UseCamelCase();
        var db = new LiteDatabase(databasePath, mapper);
        try
        {
            var raw = db.GetCollection("accounts");
            raw.EnsureIndex("identity", "$.\u0131dentity", unique: true);
            raw.Insert(new BsonDocument
            {
                ["_id"] = 1,
                ["\u0131dentity"] = "duplicate",
                ["\u0131mageUrl"] = "image"
            });

            var typed = db.GetCollection<Account>("accounts");
            if (typed.Count(x => x.ImageUrl == "image") != 1)
            {
                var migration = typeof(LiteDatabase).GetMethods()
                    .SingleOrDefault(method => method.Name == "MigrateLegacyFieldNames" && method.IsGenericMethodDefinition);
                if (migration == null) return Outcome.Reproduced;

                var callback = new Action<ILiteCollection<Account>, IReadOnlyList<BsonDocument>>(
                    (collection, indexes) =>
                    {
                        if (indexes.Any(index => index["name"].AsString == "identity"))
                        {
                            collection.EnsureIndex("identity", account => account.Identity, unique: true);
                        }
                    });
                var changed = migration.MakeGenericMethod(typeof(Account))
                    .Invoke(db, new object[] { "accounts", callback });
                if (!(changed is int count) || count != 1) return Outcome.Inconclusive;
            }
            else
            {
                return Outcome.Inconclusive;
            }
        }
        finally
        {
            db.Dispose();
        }

        using var reopened = new LiteDatabase(databasePath, mapper);
        var migrated = reopened.GetCollection<Account>("accounts");
        if (migrated.Count(x => x.ImageUrl == "image") != 1) return Outcome.Inconclusive;
        if (migrated.DeleteMany(x => x.ImageUrl == null) != 0) return Outcome.Inconclusive;

        try
        {
            migrated.Insert(new Account { Id = 2, Identity = "duplicate" });
            return Outcome.Inconclusive;
        }
        catch (LiteException)
        {
            return Outcome.Fixed;
        }
    }
    private enum Outcome
    {
        Reproduced,
        Fixed,
        Inconclusive
    }
}

public sealed class Account
{
    public int Id { get; set; }

    public string Identity { get; set; } = "";

    public string ImageUrl { get; set; } = "";
}
