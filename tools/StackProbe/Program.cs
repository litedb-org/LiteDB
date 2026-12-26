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

    [StructLayout(LayoutKind.Sequential)]
    struct Info { public nint Base, AllocationBase; public uint AllocationProtect; public ushort Partition; public nuint Size; public uint State, Protect, Type; }
    [DllImport("kernel32")] static extern void GetCurrentThreadStackLimits(out nint low, out nint high);
    [DllImport("kernel32")] static extern nuint VirtualQuery(nint address, out Info info, nuint size);

    // KB between the end of the stack and the lowest page that was ever touched
    static int Untouched()
    {
        if (!(Environment.OSVersion.Platform == PlatformID.Win32NT)) return -1;
        GetCurrentThreadStackLimits(out var low, out _);
        for (var at = low; ;)
        {
            VirtualQuery(at, out var info, (nuint)sizeof(Info));
            if (info.State == 0x1000 && (info.Protect & 0x100) == 0) return (int)((at - low) / 1024);
            at = info.Base + (nint)info.Size;
        }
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
