using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>Random operations, failed syncs, kills, reopens and power losses over a model of the page cache.</summary>
    public class FailedSyncModel_Tests
    {
        private const int Sector = 512;

        [Flags]
        public enum Faults { None = 0, Burst = 1, Torn = 2, Evict = 4, Kill = 8 }

        private sealed class Device : MemoryStream, IDurableStream
        {
            private readonly Random _random;
            private readonly Func<bool> _fail;
            private readonly HashSet<long> _dirty = new HashSet<long>();
            private readonly bool _torn;
            private byte[] _durable = Array.Empty<byte>();
            private long _cut = long.MaxValue; // shortest length since the last sync
            internal bool Dead;

            internal Device(Random random, Func<bool> fail, bool torn, Device old = null, byte[] durable = null)
            {
                _random = random; _fail = fail; _torn = torn;
                if (old != null)
                {
                    var bytes = old.ToArray();
                    base.Write(bytes, 0, bytes.Length);
                    _dirty = new HashSet<long>(old._dirty);
                    _durable = old._durable;
                    _cut = old._cut;
                    old.Dead = true;
                }
                else if (durable != null)
                {
                    base.Write(durable, 0, durable.Length);
                    _durable = (byte[])durable.Clone();
                }
                this.Position = 0;
            }

            private void Alive() { if (Dead) throw new IOException("killed"); }

            public void FlushToDisk()
            {
                this.Alive();
                var fail = _fail();
                _durable = this.Image(x => !fail || (_torn && _random.Next(2) == 0), true);
                _dirty.Clear();
                _cut = long.MaxValue;
                if (fail) throw new IOException("The device failed.");
            }

            private byte[] Image(Func<long, bool> arrives, bool length)
            {
                var image = new byte[length ? this.Length : _durable.Length];
                Buffer.BlockCopy(_durable, 0, image, 0, (int)Math.Min(_durable.Length, image.Length));
                if (length && _cut < image.Length) Array.Clear(image, (int)_cut, image.Length - (int)_cut);
                foreach (var sector in _dirty.OrderBy(x => x))
                {
                    var start = sector * Sector;
                    if (start >= Math.Min(image.Length, this.Length) || !arrives(sector)) continue;
                    Buffer.BlockCopy(this.GetBuffer(), (int)start, image, (int)start, (int)Math.Min(Sector, Math.Min(image.Length, this.Length) - start));
                }
                return image;
            }

            /// <summary>0: only what was synced; 1: everything; 2: random sectors of what was not.</summary>
            internal byte[] AfterPowerLoss(int mode) => mode == 0 ? (byte[])_durable.Clone() : this.Image(x => mode == 1 || _random.Next(2) == 0, true);

            /// <summary>Sectors that a reader sees, that the device does not have, and that no sync would write.</summary>
            internal string Hidden()
            {
                var all = new List<long>();
                for (var s = 0L; s * Sector < this.Length; s++)
                {
                    if (_dirty.Contains(s)) continue;
                    for (var i = s * Sector; i < Math.Min(this.Length, s * Sector + Sector); i++)
                        if (this.GetBuffer()[i] != (i < _durable.Length ? _durable[i] : (byte)0)) { all.Add(s); break; }
                }
                return $"{all.Count} of {this.Length / Sector} ({string.Join(",", all.Take(6))}..{all.LastOrDefault()}) dirty {_dirty.Count}";
            }

            /// <summary>The system drops clean pages: they are read from the device again.</summary>
            internal void Evict()
            {
                for (var page = 0L; page * 4096 < this.Length; page++)
                {
                    if (_random.Next(2) == 0 || Enumerable.Range(0, 8).Any(i => _dirty.Contains(page * 8 + i))) continue;
                    for (var i = page * 4096; i < Math.Min(this.Length, page * 4096 + 4096); i++)
                        this.GetBuffer()[i] = i < _durable.Length ? _durable[i] : (byte)0;
                }
            }

            public override void SetLength(long value)
            {
                this.Alive();
                if (value < this.Length) { _cut = Math.Min(_cut, value); _dirty.RemoveWhere(x => x * Sector >= value); }
                base.SetLength(value);
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                this.Alive();
                for (var s = this.Position / Sector; count > 0 && s <= (this.Position + count - 1) / Sector; s++) _dirty.Add(s);
                base.Write(buffer, offset, count);
            }

#if NETCOREAPP
            public override void Write(ReadOnlySpan<byte> buffer) => this.Write(buffer.ToArray(), 0, buffer.Length);
#endif
            public override void WriteByte(byte value) => this.Write(new[] { value }, 0, 1);
        }

        private static LiteEngine Open(Stream data, Stream log, string password, int syncs) => new LiteEngine(new EngineSettings
        {
            DataStream = data, LogStream = log, Password = password, CheckpointSyncs = syncs, CheckpointSyncsExperimental = syncs != 4,
            TransactionPageLimit = 8
        });

        private static string Read(LiteDatabase db)
        {
            var text = new StringBuilder();
            foreach (var name in db.GetCollectionNames().OrderBy(x => x, StringComparer.Ordinal))
                foreach (var doc in db.GetCollection(name).FindAll().OrderBy(x => x["_id"].AsInt32))
                {
                    Assert.Equal(new string((char)('a' + doc["v"].AsInt32 % 26), doc["n"].AsInt32), doc["x"].AsString);
                    text.Append(name).Append(':').Append(doc["_id"].AsInt32).Append('=').Append(doc["v"].AsInt32).Append(';');
                }
            return text.ToString();
        }

        private static string Text(SortedDictionary<string, SortedDictionary<int, int>> state) =>
            string.Concat(state.SelectMany(c => c.Value.Select(d => $"{c.Key}:{d.Key}={d.Value};")));

        private static SortedDictionary<string, SortedDictionary<int, int>> Parse(string text)
        {
            var state = new SortedDictionary<string, SortedDictionary<int, int>>(StringComparer.Ordinal);
            foreach (var part in text.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var a = part.Split(':', '=');
                if (!state.TryGetValue(a[0], out var c)) state[a[0]] = c = new SortedDictionary<int, int>();
                c[int.Parse(a[1])] = int.Parse(a[2]);
            }
            return state;
        }

        internal static string Run(int seed, Faults faults, string password, int syncs, bool legacy, List<string> trace, int steps = 45)
        {
            var random = new Random(seed);
            var left = 0;
            var armed = false;
            var count = 0;
            bool Fail()
            {
                count++;
                if (!armed) return false;
                if (left > 0) { left--; trace.Add($"  sync {count} fails"); return true; }
                if (random.Next(14) != 0) return false;
                if ((faults & Faults.Burst) != 0) left = random.Next(4);
                trace.Add($"  sync {count} fails");
                return true;
            }
            var torn = (faults & Faults.Torn) != 0;
            var data = new Device(random, Fail, torn);
            var log = new Device(random, Fail, torn);
            var current = "";
            var allowed = new HashSet<string> { "" };
            var confirmed = false;

            if (legacy)
            {
                using (var plainData = new MemoryStream())
                using (var plainLog = new MemoryStream())
                {
                    using (var db = new LiteDatabase(Open(plainData, plainLog, password, 4)))
                        for (var i = 0; i < 12; i++)
                            db.GetCollection("c" + i.ToString("00") + new string('n', 40)).Insert(Doc(1, i, 200));
                    ChecksumTestFiles.MakeLegacy(plainData, plainLog, password);
                    using (var db = new LiteDatabase(Open(new MemoryStream().With(plainData.ToArray()), new MemoryStream().With(plainLog.ToArray()), password, 4)))
                        current = Read(db);
                    data = new Device(random, Fail, torn, durable: plainData.ToArray());
                    log = new Device(random, Fail, torn, durable: plainLog.ToArray());
                }
                allowed = new HashSet<string> { current };
                confirmed = true;
            }
            armed = true;
            LiteEngine engine = null;
            LiteDatabase database = null;
            IBsonDataReader pinned = null;

            void Close()
            {
                try { pinned?.Dispose(); } catch (Exception) { }
                pinned = null;
                try { database?.Dispose(); } catch (Exception) { }
                database = null; engine = null;
            }

            void Reincarnate() // new streams over the same system cache
            {
                data = new Device(random, Fail, torn, data);
                log = new Device(random, Fail, torn, log);
            }

            var step = 0;
            string Check(string when)
            {
                foreach (var mode in new[] { 0, 1 + step % 2 })
                {
                    string found;
                    var d = data.AfterPowerLoss(mode);
                    var l = log.AfterPowerLoss(mode);
                    try
                    {
                        using var after = new LiteDatabase(Open(new MemoryStream().With(d), new MemoryStream().With(l), password, 4));
                        found = Read(after);
                    }
                    catch (Exception ex)
                    {
                        if (!confirmed) continue;
                        return $"{when}: power loss (mode {mode}) then {ex.GetType().Name}: {ex.Message}";
                    }
                    if (confirmed && !allowed.Contains(found)) return $"{when}: power loss (mode {mode}) lost a confirmed state; hidden data {data.Hidden()}, log {log.Hidden()}, lengths {log.Length} {l.Length}, first bad log byte {Enumerable.Range(0, (int)log.Length).FirstOrDefault(i => i >= l.Length || log.GetBuffer()[i] != l[i])}; found [{found}] expected [{string.Join(" | ", allowed)}]";
                }
                return null;
            }

            try
            {
                for (; step < steps; step++)
                {
                    if (database == null)
                    {
                        trace.Add($"  hidden sectors: data {data.Hidden()}; log {log.Hidden()}");
                        Reincarnate();
                        if ((faults & Faults.Evict) != 0 && random.Next(3) == 0) { data.Evict(); log.Evict(); trace.Add("evict"); }
                        try
                        {
                            trace.Add("open");
                            engine = Open(data, log, password, syncs);
                            database = new LiteDatabase(engine);
                            var seen = Read(database);
                            if (confirmed && !allowed.Contains(seen)) return $"step {step}: reopened without power loss, found [{seen}] expected [{string.Join(" | ", allowed)}]";
                            current = seen;
                        }
                        catch (Exception ex) when (!(ex is Xunit.Sdk.XunitException))
                        {
                            trace.Add($"  open failed: {ex.GetType().Name} {ex.Message}");
                            Close();
                            if (!(Root(ex) is IOException io && io.Message == "The device failed.") && confirmed && left == 0)
                                return $"step {step}: cannot reopen: {ex.GetType().Name}: {ex.Message}";
                            var bad = Check($"step {step} after failed open");
                            if (bad != null) return bad;
                            continue;
                        }
                    }
                    var op = random.Next(20);
                    var next = Parse(current);
                    var began = false;
                    try
                    {
                        if (op < 13)
                        {
                            var ops = random.Next(1, 5);
                            var name = "c" + random.Next(24).ToString("00") + new string('n', 40);
                            trace.Add($"commit {ops} in {name.Substring(0, 3)}");
                            void Work()
                            {
                                database.BeginTrans();
                                for (var i = 0; i < ops; i++)
                                {
                                    if (i > 1) name = "c" + random.Next(24).ToString("00") + new string('n', 40);
                                    if (!next.TryGetValue(name, out var docs)) next[name] = docs = new SortedDictionary<int, int>();
                                    var id = random.Next(6);
                                    var value = random.Next(1000);
                                    if (random.Next(6) == 0) { database.GetCollection(name).Delete(id); docs.Remove(id); }
                                    else { database.GetCollection(name).Upsert(Doc(id, value, random.Next(3) == 0 ? 30000 : 300)); docs[id] = value; }
                                }
                                began = true;
                                database.Commit();
                            }
                            if (pinned != null) MvccCheckpoint_Tests.RunThread(Work); else Work();
                            // A commit that changed nothing writes and syncs nothing.
                            if (Text(next) != current)
                            {
                                current = Text(next);
                                allowed = new HashSet<string> { current };
                                confirmed = true;
                            }
                        }
                        else if (op < 15) { trace.Add("checkpoint"); if (pinned != null) MvccCheckpoint_Tests.RunThread(() => database.Checkpoint()); else database.Checkpoint(); }
                        else if (op < 17)
                        {
                            if (pinned != null) { trace.Add("unpin"); pinned.Dispose(); pinned = null; }
                            else if (current != "")
                            {
                                trace.Add("pin");
                                pinned = engine.Query(current.Substring(0, current.IndexOf(':')), new Query());
                                pinned.Read();
                            }
                        }
                        else if (op < 19 || (faults & Faults.Kill) == 0) { trace.Add("close"); Close(); }
                        else
                        {
                            trace.Add("kill");
                            Reincarnate();
                            Close();
                        }
                    }
                    catch (Exception ex) when (!(ex is Xunit.Sdk.XunitException))
                    {
                        trace.Add($"  failed: {Root(ex).GetType().Name} {Root(ex).Message}");
                        if (!(Root(ex) is IOException)) return $"step {step}: unexpected {ex}";
                        if (began) allowed.Add(Text(next));
                        Close();
                    }
                    var problem = Check($"step {step}");
                    if (problem != null) return problem;
                }
                return null;
            }
            finally { Close(); }
        }

        private static Exception Root(Exception ex)
        {
            while (ex.InnerException != null) ex = ex.InnerException;
            return ex;
        }

        private static BsonDocument Doc(int id, int value, int n) => new BsonDocument
        {
            ["_id"] = id, ["v"] = value, ["n"] = n, ["x"] = new string((char)('a' + value % 26), n)
        };

        [Theory]
        [InlineData(Faults.None)]
        [InlineData(Faults.Kill)]
        [InlineData(Faults.Burst)]
        [InlineData(Faults.Evict | Faults.Kill)]
        [InlineData(Faults.Torn)]
        [InlineData(Faults.Burst | Faults.Kill | Faults.Evict)]
        [InlineData(Faults.Burst | Faults.Kill | Faults.Evict | Faults.Torn)]
        public void Confirmed_commits_survive(Faults faults)
        {
            // More seeds for a longer run: LITEDB_MODEL_RUNS.
            int.TryParse(Environment.GetEnvironmentVariable("LITEDB_MODEL_RUNS"), out var wanted);
            var problems = new List<string>();
            foreach (var password in new[] { null, "secret" })
                foreach (var syncs in new[] { 4, 2 })
                    foreach (var legacy in new[] { false, true })
                        for (var seed = 0; seed < (wanted > 0 ? wanted : password == null ? 3 : 1); seed++)
                        {
                            var trace = new List<string>();
                            var problem = Run(seed, faults, password, syncs, legacy, trace);
                            if (problem != null)
                                problems.Add($"password={password} syncs={syncs} legacy={legacy} seed={seed}: {problem}\n    {string.Join("\n    ", trace.Skip(Math.Max(0, trace.Count - 30)))}");
                        }
            Assert.True(problems.Count == 0, string.Join("\n", problems).Replace(new string('n', 40), ""));
        }
    }

    internal static class ModelStreams
    {
        internal static MemoryStream With(this MemoryStream stream, byte[] bytes)
        {
            stream.Write(bytes, 0, bytes.Length);
            stream.Position = 0;
            return stream;
        }
    }
}
