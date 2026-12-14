using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace LiteDB.Tests.Issues
{
    // Scratch measurement probe (f-issue2814-macos), never merged: the body of
    // Issue2814_Tests.Finite_concurrent_readers_do_not_allow_WAL_growth_far_beyond_checkpoint_budget,
    // recording the WAL peak and its shape instead of asserting it.
    public class Issue2814Probe_Tests
    {
        public static IEnumerable<object[]> Iterations()
        {
            var count = int.TryParse(Environment.GetEnvironmentVariable("LITEDB_2814_PROBE_COUNT"), out var n) ? n : 1;
            return Enumerable.Range(0, count).Select(i => new object[] { i });
        }

        [Theory]
        [MemberData(nameof(Iterations))]
        public void Probe(int iteration)
        {
            var output = Environment.GetEnvironmentVariable("LITEDB_2814_PROBE_OUT");
            using var file = new TempFile();
            long peak = 0, reads = 0, shrinks = 0, longestWindowMs = 0, longestWindowCommits = 0, peakId = 0;
            var watch = Stopwatch.StartNew();
            using (var db = new LiteDatabase(file.Filename))
            using (var stop = new CancellationTokenSource())
            using (var ready = new CountdownEvent(4))
            {
                db.CheckpointSize = 100;
                var col = db.GetCollection("rows");
                col.Insert(new BsonDocument { ["_id"] = 0, ["payload"] = "reader control" });
                db.Checkpoint();
                var errors = new ConcurrentQueue<Exception>();
                var readers = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
                {
                    ready.Signal();
                    try
                    {
                        while (!stop.IsCancellationRequested)
                        {
                            if (col.FindById(0)["payload"].AsString != "reader control") throw new InvalidOperationException("bad read");
                            Interlocked.Increment(ref reads);
                        }
                    }
                    catch (Exception ex) { errors.Enqueue(ex); }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
                var log = Path.ChangeExtension(file.Filename, null) + "-log.db";
                long last = 0, windowStart = 0, windowStartId = 1;
                var loop = Stopwatch.StartNew();
                try
                {
                    if (!ready.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("readers");
                    for (var id = 1; id <= 1000; id++)
                    {
                        col.Insert(new BsonDocument { ["_id"] = id, ["payload"] = new string((char)('A' + id % 26), 4000) });
                        var length = File.Exists(log) ? new FileInfo(log).Length : 0;
                        if (length < last)
                        {
                            shrinks++;
                            var now = loop.ElapsedMilliseconds;
                            if (now - windowStart > longestWindowMs) longestWindowMs = now - windowStart;
                            if (id - windowStartId > longestWindowCommits) longestWindowCommits = id - windowStartId;
                            windowStart = now;
                            windowStartId = id;
                        }
                        if (length > peak) { peak = length; peakId = id; }
                        last = length;
                    }
                    if (loop.ElapsedMilliseconds - windowStart > longestWindowMs) longestWindowMs = loop.ElapsedMilliseconds - windowStart;
                    if (1000 - windowStartId > longestWindowCommits) longestWindowCommits = 1000 - windowStartId;
                }
                finally
                {
                    stop.Cancel();
                    Task.WaitAll(readers, TimeSpan.FromSeconds(30));
                }
                var loopMs = loop.ElapsedMilliseconds;
                var line = string.Join(",", iteration, peak, peak / 8192, peakId, shrinks, longestWindowMs, longestWindowCommits,
                    loopMs, reads, errors.Count, Environment.ProcessorCount);
                if (output != null) File.AppendAllText(output, line + Environment.NewLine);
                if (!errors.IsEmpty) throw errors.First();
            }
        }
    }
}
