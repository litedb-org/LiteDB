// Temporary: how much stack is left at the deepest point of each guarded operation, per nesting depth.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using LiteDB;

static unsafe class Program
{
    class Node { public Node next { get; set; } public bool leaf { get; set; } }
    class CNode { public CNode(CNode next, bool leaf) { this.next = next; this.leaf = leaf; } public CNode next { get; } public bool leaf { get; } }
    class Failing { public Failing next { get; set; } public int value => next == null ? throw new InvalidOperationException("broken") : 1; }

    class Bad<T> { public Bad<T> next { get; set; } public T bad { get; set; } }
    class Throwing { public Throwing() => throw new InvalidOperationException("broken"); }
    class BsonThrowing { [BsonCtor] public BsonThrowing(int x) => throw new InvalidOperationException("broken"); }
    interface IUnknown { }
    class Broken { public int member { get; set; } }

    [DllImport("kernel32")] static extern void GetCurrentThreadStackLimits(out IntPtr low, out IntPtr high);
    [DllImport("kernel32")] static extern IntPtr VirtualQuery(IntPtr address, byte* info, IntPtr size);

    // KB between the end of the stack and the lowest page that was ever written (new pages are zero)
    static int Untouched()
    {
        if (Environment.OSVersion.Platform != PlatformID.Win32NT) return -1;
        GetCurrentThreadStackLimits(out var low, out _);
        var info = stackalloc byte[48];
        for (var page = 0; ; page++)
        {
            var at = (byte*)low + page * 4096;
            if (VirtualQuery((IntPtr)at, info, (IntPtr)(IntPtr.Size == 8 ? 48 : 28)) == IntPtr.Zero) return -2;
            var state = *(uint*)(info + (IntPtr.Size == 8 ? 32 : 16));
            var protect = *(uint*)(info + (IntPtr.Size == 8 ? 36 : 20));
            if (state != 0x1000 || protect != 4) continue;
            for (var i = 0; i < 4096; i += 8) if (*(long*)(at + i) != 0) return page * 4;
        }
    }

    static Func<Action> WithBad<T>(int n)
    {
        var mapper = new BsonMapper();
        var resolve = mapper.ResolveMember;
        mapper.ResolveMember = (type, member, map) => { if (type == typeof(Broken)) throw new InvalidOperationException("broken"); resolve?.Invoke(type, member, map); };
        var d = Nest(n, new BsonDocument { ["bad"] = new BsonDocument { ["x"] = 1 } });
        return () => () => mapper.Deserialize<Bad<T>>(d);
    }

    static BsonValue Nest(int levels, BsonValue leaf)
    {
        for (var i = 0; i < levels; i++) leaf = new BsonDocument { ["next"] = leaf };
        return leaf;
    }

    static Func<Action> Operation(string name, int n)
    {
        var mapper = new BsonMapper();
        switch (name)
        {
            case "map": { var d = Nest(n, new BsonDocument { ["leaf"] = "x" }); return () => () => mapper.Deserialize<Node>(d); }
            case "newthrows": return WithBad<Throwing>(n);
            case "bsonctor": return WithBad<BsonThrowing>(n);
            case "iface": return WithBad<IUnknown>(n);
            case "mapfail": return WithBad<Broken>(n);
            case "ctor": { var d = Nest(n, new BsonDocument { ["leaf"] = "x" }); return () => () => mapper.Deserialize<CNode>(d); }
            case "fail": { var f = new Failing(); for (var i = 0; i < n; i++) f = new Failing { next = f }; mapper.MaxDepth = 1 << 20; return () => () => mapper.ToDocument(f); }
            case "ok": { var d = Nest(n, new BsonDocument { ["leaf"] = true }); return () => () => mapper.Deserialize<Node>(d); }
            case "hash": { var d = Nest(n, 1); return () => () => d.GetHashCode(); }
            case "compare": { var d = Nest(n, 1); var e = Nest(n, 1); return () => () => d.CompareTo(e); }
            case "pretty": { var d = Nest(n, 1); return () => () => { using var w = new System.IO.StringWriter(); new JsonWriter(w) { Pretty = true }.Serialize(d); }; }
            case "parse": { var s = string.Concat(Enumerable.Repeat("{\"n\":", n)) + "1" + new string('}', n); return () => () => JsonSerializer.Deserialize(s); }
            case "bson": { var d = (BsonDocument)Nest(n, 1); return () => () => BsonSerializer.Serialize(d); }
            default: throw new ArgumentException(name);
        }
    }

    static (int code, int untouched) Run(string name, int n, int kilobytes)
    {
        var code = 0; var untouched = 0;
        var action = Operation(name, n)();
        var t = new Thread(() =>
        {
            try { action(); } catch (LiteException e) { code = e.ErrorCode; }
            untouched = Untouched();
        }, kilobytes * 1024);
        t.Start(); t.Join();
        return (code, untouched);
    }

    // Runs an engine operation with exactly this much stack left. Returns "code untouched".
    static (string code, int untouched) RunWithFree(Action action, int free)
    {
        var code = ""; var untouched = 0;
        var t = new Thread(() =>
        {
            byte here;
            GetCurrentThreadStackLimits(out var low, out _);
            Use((int)((long)&here - (long)low) - free * 1024, () =>
            {
                try { action(); code = "ok"; } catch (LiteException e) { code = e.ErrorCode.ToString(); } catch (Exception e) { code = e.GetType().Name; }
            });
            untouched = Untouched();
        }, 1024 * 1024);
        t.Start(); t.Join();
        return (code, untouched);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void Use(int bytes, Action action) { var used = stackalloc byte[bytes]; used[0] = 0; action(); }

    static void Engine(string connection)
    {
        var file = System.IO.Path.GetTempFileName(); System.IO.File.Delete(file);
        using var db = new LiteDatabase("filename=" + file + ";connection=" + connection);
        var rows = db.GetCollection("rows");
        var id = 0;
        for (var i = 0; i < 20; i++) rows.Insert(new BsonDocument { ["_id"] = ++id, ["value"] = Nest(60, 1) });
        for (var i = 0; i < 5; i++) rows.Insert(new BsonDocument { ["_id"] = ++id, ["value"] = Nest(240, 1) });
        var deep = Nest(240, 1);
        var operations = new Dictionary<string, Action>
        {
            ["store60"] = () => rows.Insert(new BsonDocument { ["_id"] = ++id, ["value"] = Nest(60, 1) }),
            ["store100"] = () => rows.Insert(new BsonDocument { ["_id"] = ++id, ["value"] = Nest(100, 1) }),
            ["find"] = () => rows.Find("$.value = @0", new BsonDocument { ["0"] = deep }).ToList(),
            ["in"] = () => rows.Find("$.value IN [@0]", new BsonDocument { ["0"] = deep }).ToList(),
            ["order"] = () => rows.Query().OrderBy("$.value").ToList(),
            ["group"] = () => db.Execute("SELECT @key FROM rows GROUP BY $.value").ToList(),
            ["delete"] = () => rows.DeleteMany("$.value = @0 AND $._id > 100000", new BsonDocument { ["0"] = deep }),
        };
        foreach (var operation in operations)
        {
            var least = int.MaxValue; var at = 0; var codes = new SortedSet<string>();
            for (var round = 0; round < (Environment.Version.Major == 4 ? 1 : 3); round++)
                for (var free = 240; free >= 112; free -= 4)
                {
                    Console.Error.WriteLine(operation.Key + " " + free);
                    var (code, untouched) = RunWithFree(operation.Value, free);
                    codes.Add(code);
                    if (untouched < least) { least = untouched; at = free; }
                }
            Console.WriteLine($"{connection}-{operation.Key} 1024 KB: edge 0, least untouched {least} KB at {at}, when refused {string.Join("/", codes)} KB");
        }
    }

    static void Main(string[] a)
    {
        if (a[0] == "engine") { Engine("direct"); Engine("shared"); return; }
        var name = a[0]; var kb = int.Parse(a[1]);
        if (a.Length > 2) // cold: one single call at a given depth
        {
            var (c, u) = Run(name, int.Parse(a[2]), kb);
            Console.WriteLine($"{name} cold depth {a[2]}: code {c}, {u} KB untouched");
            return;
        }
        int lo = 1, hi = 200_000;
        // several rounds, because better code uses less stack
        for (var round = 0; round < 3; round++)
        {
            lo = 1; hi = 60_000;
            while (hi - lo > 1) { var mid = (lo + hi) / 2; if (Run(name, mid, kb).code == 201) hi = mid; else lo = mid; }
        }
        var min = int.MaxValue; var at = 0; var minRefused = int.MaxValue;
        for (var n = Math.Max(1, hi - 40); n < hi + 10; n++)
            for (var i = 0; i < 4; i++)
            {
                var (c, u) = Run(name, n, kb);
                if (c == 201) minRefused = Math.Min(minRefused, u); else if (u < min) { min = u; at = n; }
            }
        Console.WriteLine($"{name} {kb} KB: edge {hi}, least untouched {min} KB at {at}, when refused {minRefused} KB");
    }
}
