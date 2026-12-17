using System.Diagnostics;
using LiteDB;
// open-cheap scratch probe. args: mode iterations dir [docs]
var mode = args[0]; var n = int.Parse(args[1]); var dir = args[2] == "-" ? Path.Combine(Path.GetTempPath(), "ocp-" + Guid.NewGuid().ToString("N")) : args[2];
var docs = args.Length > 3 ? int.Parse(args[3]) : 2000;
Directory.CreateDirectory(dir);
var path = Path.Combine(dir, "main.db");
ConnectionString Cs()
{
    var c = new ConnectionString { Filename = path, Collation = new Collation(127, System.Globalization.CompareOptions.Ordinal) };
#if V6
    c.DurableCommits = false;
#endif
    switch (mode)
    {
        case "direct": c.Connection = ConnectionType.Direct; break;
        case "shared": c.Connection = ConnectionType.Shared; break;
#if V6
        case "legacy": c.Connection = ConnectionType.Shared; Set(c, "SharedOneFile", false); Set(c, "SharedLinger", 0); break;
        case "onefile0": c.Connection = ConnectionType.Shared; Set(c, "SharedOneFile", true); Set(c, "SharedLinger", 0); break;
        case "onefile": c.Connection = ConnectionType.Shared; Set(c, "SharedOneFile", true); break;
#endif
        default: throw new ArgumentException(mode);
    }
    return c;
}
using (var db = new LiteDatabase(Cs()))
{
    var col = db.GetCollection("documents");
    if (col.Count() == 0)
    {
        col.EnsureIndex("Key", true);
        db.BeginTrans();
        for (int i = 1; i <= docs; i++) col.Insert(new BsonDocument { ["_id"] = i, ["Key"] = i * 17, ["Payload"] = new string('x', 90) });
        db.Commit();
    }
    db.Checkpoint();
}
static void Set(ConnectionString c, string name, object value)
{
    var p = typeof(ConnectionString).GetProperty(name);
    // Phase 1 has only the legacy Shared protocol: absent one-file/linger settings mean legacy, linger 0.
    if (p == null) { if (value is false || value is 0) return; throw new NotSupportedException(name); }
    p.SetValue(c, value);
}
var prof = Type.GetType("LiteDB.OpenProf, LiteDB");
void Cycle(long[] t)
{
    var a = Stopwatch.GetTimestamp();
    var db = new LiteDatabase(Cs());
    var b = Stopwatch.GetTimestamp();
    if (db.GetCollectionNames().Single() != "documents") throw new Exception("names");
    var c = Stopwatch.GetTimestamp();
    db.Dispose();
    var d = Stopwatch.GetTimestamp();
    t[0] = b - a; t[1] = c - b; t[2] = d - c;
}
var tt = new long[3];
for (int i = 0; i < 40; i++) Cycle(tt);
prof?.GetMethod("Reset")!.Invoke(null, null);
File.Exists("/__probe_begin__");
var open = new double[n]; var query = new double[n]; var close = new double[n];
var batches = new List<double>();
double batch = 0;
for (int i = 0; i < n; i++)
{
    Cycle(tt);
    double f = 1_000_000.0 / Stopwatch.Frequency;
    open[i] = tt[0] * f; query[i] = tt[1] * f; close[i] = tt[2] * f;
    batch += open[i] + query[i] + close[i];
    if ((i + 1) % 20 == 0) { batches.Add(batch / 1000.0); batch = 0; }
}
File.Exists("/__probe_end__");
double Med(IEnumerable<double> v) { var a = v.OrderBy(x => x).ToArray(); return a.Length == 0 ? 0 : a[a.Length / 2]; }
Console.WriteLine($"RESULT mode={mode} n={n} open_us={Med(open):F1} query_us={Med(query):F1} close_us={Med(close):F1} cycle_us={Med(open.Select((x, i) => x + query[i] + close[i])):F1} batch20_ms_median={Med(batches):F3} mean_cycle_us={open.Average() + query.Average() + close.Average():F1}");
if (prof != null && (bool)prof.GetField("On")!.GetValue(null)!)
    Console.WriteLine("PROFILE\n" + prof.GetMethod("Dump")!.Invoke(null, new object[] { n }));
