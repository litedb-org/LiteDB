using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

// perf-3145 diagnostic: cost of a device flush after one checkpoint interval of WAL-shaped writes.
// CI only. 1000 frames of 8256 bytes per cycle, written as 4-frame commits, then FlushFileBuffers/fsync.
if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") throw new InvalidOperationException("CI only");
const int Frame = 8256, Page = 8192, Frames = 1000, Cycles = 12;
var root = Path.Combine(Path.GetTempPath(), "flushprobe-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var payload = new byte[4 * Frame];
new Random(1).NextBytes(payload);
var results = new Dictionary<string, object>();
void Run(string name, Action<FileStream, int> cycle, Action<FileStream>? prepare = null, Action<FileStream>? after = null, FileOptions options = FileOptions.RandomAccess)
{
    var path = Path.Combine(root, name + ".bin");
    using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, Page, options);
    prepare?.Invoke(fs);
    var writes = new List<double>(); var flushes = new List<double>(); var afters = new List<double>();
    for (var c = 0; c < Cycles; c++)
    {
        var w = Stopwatch.StartNew(); cycle(fs, c); fs.Flush(false); writes.Add(w.Elapsed.TotalMilliseconds);
        var f = Stopwatch.StartNew(); fs.Flush(true); flushes.Add(f.Elapsed.TotalMilliseconds);
        var a = Stopwatch.StartNew(); after?.Invoke(fs); afters.Add(a.Elapsed.TotalMilliseconds);
    }
    double Med(List<double> v) { var s = v.Skip(2).OrderBy(x => x).ToList(); return s[s.Count / 2]; }
    results[name] = new { writeMs = Med(writes), flushMs = Med(flushes), afterMs = Med(afters), flushes, afters };
    Console.WriteLine($"{name}: write {Med(writes):F2} ms, flush {Med(flushes):F2} ms, after {Med(afters):F2} ms");
}
void Append(FileStream fs, int c) { for (var i = 0; i < Frames / 4; i++) fs.Write(payload, 0, payload.Length); }
void AppendPadded(FileStream fs, int c)
{
    for (var i = 0; i < Frames / 4; i++)
    {
        fs.Write(payload, 0, payload.Length);
        var aligned = (fs.Position + Page - 1) / Page * Page; // v6 pads each commit to 8 KiB in its final write
        if (aligned != fs.Position) { fs.Write(new byte[aligned - fs.Position]); }
        fs.Position = aligned;
    }
}
void TruncateAndSync(FileStream fs) { fs.SetLength(0); fs.Flush(true); fs.Position = 0; }
void Reserve(FileStream fs)
{
    if (!OperatingSystem.IsWindows()) return;
    var info = 16L * 1024 * 1024;
    if (!SetFileInformationByHandle(fs.SafeFileHandle, 5 /* FileAllocationInfo */, ref info, 8)) throw new IOException("reserve " + Marshal.GetLastWin32Error());
}
// v6-like: append padded commits, sync, truncate to 0 and sync (salt step aside).
Run("append-pad-truncate", AppendPadded, after: TruncateAndSync);
Run("append-truncate", Append, after: TruncateAndSync);
Run("append-pad-truncate-reserve", AppendPadded, prepare: Reserve, after: fs => { TruncateAndSync(fs); Reserve(fs); });
// No truncation: overwrite the same extent each cycle (file keeps its size and allocation).
Run("overwrite-in-place", (fs, c) => { fs.Position = 0; AppendPadded(fs, c); });
// Ever-growing append without truncation.
Run("append-grow", AppendPadded);
// Truncate without syncing the truncation.
Run("append-pad-truncate-nosync", AppendPadded, after: fs => { fs.SetLength(0); fs.Position = 0; });
// Data-file shaped: 1000 random 8 KiB page overwrites in an existing 64 MiB file.
var rng = new Random(2);
Run("data-overwrite", (fs, c) => { for (var i = 0; i < Frames; i++) { fs.Position = (long)rng.Next(8192) * Page; fs.Write(payload, 0, Page); } },
    prepare: fs => { fs.SetLength(64L * 1024 * 1024); fs.Position = 0; var z = new byte[1 << 20]; for (var i = 0; i < 64; i++) fs.Write(z); fs.Flush(true); });
// Data-file shaped but sequential new pages (growing data file).
Run("data-append", (fs, c) => { for (var i = 0; i < Frames; i++) fs.Write(payload, 0, Page); });
File.WriteAllText(args[0], JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
Directory.Delete(root, true);

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, int infoClass, ref long info, int size);
