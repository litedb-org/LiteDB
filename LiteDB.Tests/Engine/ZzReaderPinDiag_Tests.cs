using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteDB.Engine;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Tests.Engine
{
    public class ZzReaderPinDiag_Tests
    {
        private readonly ITestOutputHelper _out;
        public ZzReaderPinDiag_Tests(ITestOutputHelper o) => _out = o;

        private static BsonDocument Doc(int id, int value) =>
            new BsonDocument { ["_id"] = id, ["value"] = value, ["payload"] = new string('p', 200) };

        internal static readonly AsyncLocal<string> Tag = new AsyncLocal<string>();
        private static async Task<(bool ok, string file)> Once(string root)
        {
            var dir = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Tag.Value = dir;
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "test.db");
            using var engine = new SharedEngine(new EngineSettings { SharedOneFile = false, Filename = file });
            engine.PinIdleLimit = TimeSpan.FromMinutes(10);
            engine.PinHoldLimit = TimeSpan.FromMinutes(10);
            engine.Insert("docs", Enumerable.Range(1, 200).Select(id => Doc(id, 0)), BsonAutoId.Int32);
            var reader = engine.Query("docs", new Query());
            reader.Read();
            engine.Update("docs", new[] { Doc(1, 1) });
            await Task.Run(reader.Dispose);
            var ok = !File.Exists(FileHelper.GetLogFile(file));
            return (ok, file);
        }

        [Fact]
        public async Task Stress()
        {
            var started = DateTime.UtcNow;
            var iterations = int.Parse(Environment.GetEnvironmentVariable("DIAG_N") ?? "300");
            var parallel = int.Parse(Environment.GetEnvironmentVariable("DIAG_P") ?? "1");
            var root = Path.Combine(Path.GetTempPath(), "litedb-diag-" + Guid.NewGuid().ToString("N"));
            var trace = new ConcurrentQueue<string>();
            SharedEngine.DiagTrace = m => trace.Enqueue(Environment.CurrentManagedThreadId + " " + m + " [tag " + Tag.Value + "]");
            var fails = new ConcurrentBag<string>();
            var done = 0;
            try
            {
                await Task.WhenAll(Enumerable.Range(0, parallel).Select(_ => Task.Run(async () =>
                {
                    for (var i = 0; i < iterations; i++)
                    {
                        var (ok, file) = await Once(root);
                        Interlocked.Increment(ref done);
                        if (!ok) fails.Add(file);
                    }
                })));
            }
            finally { SharedEngine.DiagTrace = null; }
            var all = trace.ToArray();
            _out.WriteLine($"runs={done} fails={fails.Count} seconds={(DateTime.UtcNow - started).TotalSeconds:F0}");
            Console.WriteLine($"DIAG runs={done} fails={fails.Count}");
            foreach (var grp in all.Where(l => l.Contains("litedb-diag-")).Select(l => System.Text.RegularExpressions.Regex.Replace(l.Substring(l.IndexOf(' ') + 1), @"\[tag [^\]]*\]|/\S*|owner=\d+", "")).GroupBy(l => l).Select(g => g.Key + " x" + g.Count())) _out.WriteLine("summary " + grp);
            foreach (var f in fails.Take(5))
            {
                _out.WriteLine("FAIL " + f);
                var dir = Path.GetDirectoryName(f);
                foreach (var l in all.Where(l => l.Contains(dir))) _out.WriteLine("  " + l);
            }
            try { Directory.Delete(root, true); } catch { }
            Assert.Empty(fails);
        }
    }
}
