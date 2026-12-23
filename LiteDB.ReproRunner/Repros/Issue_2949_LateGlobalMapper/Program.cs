using System;
using System.IO;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_2949_LateGlobalMapper;

/// <summary>
/// Repro of a regression introduced by pull request #2949. Exit code 0 means the bug reproduced, which the known-bad
/// LiteDB pinned in the .csproj must do; any other exit code means it did not, which the fixed
/// source must do. Catch the bug's own exception inside <see cref="Reproduce"/>: an escaping
/// exception counts as "did not reproduce".
/// </summary>
internal static class Program
{
    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var context = ReproContext.FromEnvironment();
        var directory = context.SharedDatabaseRoot
            ?? Path.Combine(Path.GetTempPath(), "Issue_2949_LateGlobalMapper-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var reproduced = Reproduce(Path.Combine(directory, "repro.db"));
            host.SendResult(reproduced, reproduced ? "The bug reproduced." : "The bug did not reproduce.");
            return reproduced ? 0 : 1;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    /// <summary>
    /// True when an open database ignored every setting applied to its mapper-to-be afterwards: the
    /// password converter did not run and the collection resolver was not asked, as 5.0.21 did both.
    /// </summary>
    private static bool Reproduce(string databasePath)
    {
        // Published development packages require this acknowledgement; source may omit it.
        typeof(LiteDatabase).Assembly.GetType("LiteDB.LiteDBPragmas")
            ?.GetMethod("I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS")?.Invoke(null, null);

        var original = BsonMapper.Global;
        BsonMapper.Global = new BsonMapper();
        try
        {
            using (var db = new LiteDatabase(databasePath))
            {
                BsonMapper.Global.RegisterType<Password>(
                    value => "ENC(" + value.Value + ")",
                    bson => new Password { Value = bson.AsString.Substring(4, bson.AsString.Length - 5) });
                BsonMapper.Global.ResolveCollectionName = type => "my_" + type.Name;
                db.GetCollection<Account>().Insert(new Account { Id = 1, Password = new Password { Value = "secret" } });
            }

            using var raw = new LiteDatabase(databasePath, new BsonMapper());
            var collection = raw.GetCollectionNames().Single();
            var stored = raw.GetCollection(collection).FindById(1)["Password"];
            Console.WriteLine($"collection={collection}, stored password={stored}");

            if (collection == "my_Account" && stored.IsString && stored.AsString == "ENC(secret)") return false;
            if (collection == "Account" && stored.IsDocument && stored["Value"].AsString == "secret") return true;
            throw new InvalidOperationException("Neither the bug nor the 5.0.21 behavior.");
        }
        finally
        {
            BsonMapper.Global = original;
        }
    }

    private sealed class Account
    {
        public int Id { get; set; }
        public Password Password { get; set; } = new();
    }

    private sealed class Password
    {
        public string Value { get; set; } = "";
    }
}
