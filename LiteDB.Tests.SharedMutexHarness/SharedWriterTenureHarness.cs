using LiteDB;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using System.Reflection;

internal static class SharedWriterTenureHarness
{
    // scripts/verify-shared-request-expiry.ps1 compiles this file unchanged against the real
    // known-bad revision, which predates SharedWriterRequests.StallRenewal. Reach the hook by
    // reflection so both revisions build from identical source; on a revision without it a mode
    // that asks for a stall fails at once instead of silently renewing.
    private static readonly FieldInfo StallRenewalHook =
        typeof(SharedWriterRequests).GetField("StallRenewal", BindingFlags.Static | BindingFlags.NonPublic);

    private static void StallRenewal(bool stall)
    {
        if (StallRenewalHook == null)
        {
            if (!stall) return; // Nothing to undo: such a revision always renews.
            throw new InvalidOperationException("This revision has no SharedWriterRequests.StallRenewal hook.");
        }
        StallRenewalHook.SetValue(null, stall ? (Func<bool>)(() => true) : null);
    }

    internal static bool TryRun(string mode, string filename, string[] args)
    {
        if (mode == "hold-turnstile")
        {
            // A waiter queued at the turnstile, to be killed there by the parent.
            var name = SharedMutexNameFactory.Create(filename, SharedMutexNameStrategy.Default);
            var turn = SharedMutexFactory.Create(name + ".Turn");
            if (!turn.WaitOne(TimeSpan.FromSeconds(20))) throw new InvalidOperationException("turnstile busy");
            Console.WriteLine("held");
            Console.ReadLine();
            GC.KeepAlive(turn);
            return true;
        }
        if (mode == "one-file-protected-reader")
        {
            // Opened when told to, by then without write access to -shm. The result stays open until this process is killed.
            Console.ReadLine();
            using var reading = new LiteDatabase("Filename=" + filename + ";Connection=shared;ReadOnly=true");
            using var rows = reading.GetCollection("docs").FindAll().GetEnumerator();
            if (!rows.MoveNext()) throw new InvalidOperationException("no rows");
            Console.WriteLine("reading");
            Console.ReadLine();
            return true;
        }
        if (mode == "one-file-attach-plain")
        {
            // An ordinary attach, timed from its start; it stays attached and idle until told to close.
            Console.WriteLine("starting");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            SharedEngine attached = null;
            try
            {
                attached = new SharedEngine(new EngineSettings { Filename = filename, SharedOneFile = true });
                Console.WriteLine("attached " + clock.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                Console.WriteLine("failed " + clock.ElapsedMilliseconds + " " + ex.GetType().Name + ": " + ex.Message.Replace('\n', ' '));
            }
            Console.ReadLine();
            attached?.Dispose();
            Console.WriteLine("done");
            return true;
        }
        if (mode == "one-file-attach-lapsed")
        {
            // An attach whose request record lapses while it waits for main: its renewal stops
            // once the request is admitted, as with a starved thread pool.
            SharedMemoryAuthority.BootstrapStage = stage =>
            {
                if (stage != "claimed") return;
                Console.WriteLine("claimed");
                if (Console.ReadLine() != "go") throw new InvalidOperationException("Expected go.");
            };
            SharedWriterRequests.RequestStage = stage =>
            {
                if (stage != "request-admitted") return;
                StallRenewal(true);
                Console.WriteLine("stalled");
            };
            var clock = System.Diagnostics.Stopwatch.StartNew();
            SharedEngine attached = null;
            try
            {
                attached = new SharedEngine(new EngineSettings { Filename = filename, SharedOneFile = true });
                Console.WriteLine("attached " + clock.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                Console.WriteLine("failed " + clock.ElapsedMilliseconds + " " + ex.GetType().Name + ": " + ex.Message.Replace('\n', ' '));
            }
            finally
            {
                SharedWriterRequests.RequestStage = null;
                SharedMemoryAuthority.BootstrapStage = null;
                StallRenewal(false);
            }
            // Attached and idle until told to close: it asks for nothing more.
            Console.ReadLine();
            attached?.Dispose();
            Console.WriteLine("done");
            return true;
        }
        if (mode == "one-file-tenure-deferred-request")
        {
            // Finish runtime/process startup before the parent enters its bounded
            // expiry interleaving; publication itself still occurs only on go.
            Console.WriteLine("started");
            if (Console.ReadLine() != "publish") throw new InvalidOperationException("Expected deferred publication.");
            mode = "one-file-tenure-request";
        }
        if (mode != "one-file-tenure" && mode != "one-file-tenure-request") return false;
        var observed = false;
        if (mode == "one-file-tenure-request") SharedWriterRequests.RequestStage = stage =>
        {
            if (stage == "request-published" && !observed)
            {
                observed = true;
                Console.WriteLine("requested");
                // While published and told to: "stall" stops this process's renewal, as a starved
                // thread pool does, so its record lapses while it keeps waiting; "renew" lets the
                // renewal timer run again. Any other line continues the request.
                string line;
                while ((line = Console.ReadLine()) == "stall" || line == "renew")
                {
                    StallRenewal(line == "stall");
                    Console.WriteLine(line == "stall" ? "stalled" : "renewing");
                }
            }
            if (stage == "request-admitted") Console.WriteLine("waiting-main");
        };
        using var engine = new SharedEngine(new EngineSettings { Filename = filename, SharedOneFile = true });
        SharedWriterRequests.RequestStage = null;
        using var db = new LiteDatabase(engine, disposeOnClose: false);
        Console.WriteLine("ready");
        System.Collections.Generic.IEnumerator<BsonDocument> cursor = null;
        string command;
        while ((command = Console.ReadLine()) != null)
        {
            var parts = command.Split(' ');
            var id = parts.Length > 1 ? int.Parse(parts[1]) : 0;
            switch (parts[0])
            {
                case "write":
                    db.GetCollection("tenure").Insert(Row(id));
                    Console.WriteLine("wrote " + id);
                    break;
                case "begin":
                    db.BeginTrans();
                    db.GetCollection("tenure").Insert(Row(id));
                    Console.WriteLine("begun");
                    break;
                case "commit": db.Commit(); Console.WriteLine("committed"); break;
                case "rollback": db.Rollback(); Console.WriteLine("rolled-back"); break;
                case "loop":
                    for (var n = 0; n < 24; n++)
                    {
                        db.GetCollection("tenure").Insert(Row(id * 100 + n));
                        Console.WriteLine("wrote " + (id * 100 + n));
                    }
                    Console.WriteLine("loop-done");
                    break;
                case "read":
                    // A read after a peer's commit is cold: it must ask for main and see that commit.
                    Console.WriteLine("value " + db.GetCollection("docs").FindById(id)["value"].AsInt32);
                    break;
                case "cursor":
                    cursor = db.GetCollection("docs").FindAll().GetEnumerator();
                    cursor.MoveNext();
                    Console.WriteLine("cursor " + cursor.Current["value"].AsInt32);
                    break;
                case "drain":
                    var rows = 0; var sum = 0;
                    while (cursor.MoveNext()) { rows++; sum += cursor.Current["value"].AsInt32; }
                    cursor.Dispose(); cursor = null;
                    Console.WriteLine("drained " + rows + " " + sum);
                    break;
                case "close": cursor?.Dispose(); Console.WriteLine("done"); return true;
                default: throw new InvalidOperationException(command);
            }
        }
        return true;
    }
    private static BsonDocument Row(int id) => new BsonDocument
    { ["_id"] = id, ["value"] = id, ["payload"] = new string('t', 256) };
}
