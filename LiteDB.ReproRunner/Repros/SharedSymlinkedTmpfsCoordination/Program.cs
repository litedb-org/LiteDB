using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace SharedSymlinkedTmpfsCoordination;

// Mapped Shared coordination is limited to qualified local filesystems; tmpfs
// keeps the protected protocol. The known-bad volume check matched the longest
// mount *name* prefix, so a directory symlinked into /dev/shm qualified by the
// spelling of its parent volume and the database on tmpfs got mapped
// coordination files. The candidate classifies the filesystem holding the path.
internal static class Program
{
    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);
        var id = Guid.NewGuid().ToString("N");
        var qualified = Path.Combine(ReproContext.FromEnvironment().SharedDatabaseRoot ?? Path.GetTempPath(), "symlink-volume-" + id);
        var tmpfs = Path.Combine("/dev/shm", "litedb-symlink-volume-" + id);
        var link = Path.Combine(qualified, "link");
        try
        {
            if (!OperatingSystem.IsLinux() || !Directory.Exists("/dev/shm"))
                throw new InvalidOperationException("Requires Linux with tmpfs at /dev/shm");
            Directory.CreateDirectory(qualified);
            Directory.CreateDirectory(tmpfs);
            Directory.CreateSymbolicLink(link, tmpfs);
            // Positive control: repeated operations on a qualified volume attach mapped coordination.
            Require(Coordinated(Path.Combine(qualified, "control.db")), "Qualified-volume control did not attach coordination");
            // Contract control: the same database spelled by its real tmpfs path never attaches.
            Require(!Coordinated(Path.Combine(tmpfs, "direct.db")), "Direct tmpfs path attached coordination");
            var reproduced = Coordinated(Path.Combine(link, "aliased.db"));
            var message = reproduced
                ? "REPRODUCED: a tmpfs database reached through a symlinked directory attached mapped coordination."
                : "FIXED: a symlinked tmpfs directory is classified by its target and keeps the protected protocol.";
            Console.WriteLine(message);
            host.SendResult(reproduced, message);
            return reproduced ? 0 : 1;
        }
        catch (Exception error)
        {
            host.SendResult(false, "INCONCLUSIVE: " + error);
            Console.Error.WriteLine(error);
            return 2;
        }
        finally
        {
            if (Directory.Exists(qualified)) Directory.Delete(qualified, true);
            if (Directory.Exists(tmpfs)) Directory.Delete(tmpfs, true);
        }
    }

    // True when the open connection created the mapped coordination state file.
    private static bool Coordinated(string filename)
    {
        using var db = new LiteDatabase(LeaseFileShared(filename));
        var docs = db.GetCollection("docs");
        docs.Insert(new BsonDocument { ["_id"] = 1, ["value"] = 7 });
        for (var i = 0; i < 3; i++) Require(docs.FindById(1)["value"].AsInt32 == 7, "Wrong row");
        return File.Exists(filename + "-shared-state");
    }

    /// <summary>
    /// <c>&lt;db&gt;-shared-state</c> belongs to the lease-file Shared protocol. Builds whose default is
    /// one-file coordination select it only with "shared one file=false"; the known-bad build has
    /// no such key and ignores it, as it ignores any unknown key. The connection-string form
    /// compiles against both.
    /// </summary>
    private static ConnectionString LeaseFileShared(string path) =>
        new ConnectionString("connection=shared;shared one file=false") { Filename = path };

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
