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

    static void Main(string[] a)
    {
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
