"""Summarize p3-tenure-pressure artifacts: summarize.py <dir-with-one-subdir-per-os> [--probe]"""
import json
import statistics
import sys
from pathlib import Path


def med(values):
    return statistics.median(values) if values else float("nan")


def main():
    root = Path(sys.argv[1])
    probe = "--probe" in sys.argv
    for leg in sorted(p for p in root.iterdir() if p.is_dir()):
        rows = json.loads((leg / "all.json").read_text())
        ok = [r for r in rows if not r["failed"]]
        print(f"\n## {leg.name}: {len(rows)} samples, {len(rows) - len(ok)} failed, plan {rows[0]['plan']}, "
              f"harness {ok[0]['processes'][0]['harnessCommit'][:9] if ok else '?'}")
        for r in rows:
            if r["failed"]:
                print("FAILED", r["id"], r["round"], r["error"][:300].replace("\n", " | "))
        ids = []
        for r in rows:
            if r["id"] not in ids:
                ids.append(r["id"])
        print("| cell | n | median ms (min-max of round medians) | mean ms | p99 ms | max ms | peer n | peer median / p99 / max ms | peer stale | WAL MB at end |")
        print("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |")
        table = {}
        for cell in ids:
            mine = [r for r in ok if r["id"] == cell]
            table[cell] = mine
            if not mine:
                continue
            m = [r["medianMs"] for r in mine]
            peers = [r["processes"][1] for r in mine if len(r["processes"]) > 1 and r.get("kind") != "four"]
            timed = [p for p in peers if "medianMs" in p]
            peer = (f"{med([p['medianMs'] for p in timed]):.2f} / {med([p['p99Ms'] for p in timed]):.1f} / "
                    f"{max(p['maxMs'] for p in timed):.1f}") if timed else ""
            print(f"| {cell} | {len(mine)} | {med(m):.3f} ({min(m):.3f}-{max(m):.3f}) | {med([r['meanMs'] for r in mine]):.3f} | "
                  f"{med([r['p99Ms'] for r in mine]):.2f} | {max(r['maxMs'] for r in mine):.1f} | "
                  f"{med([p['peerRequests'] for p in peers]) if peers else ''} | {peer} | "
                  f"{sum(p['peerStale'] for p in peers) if peers else ''} | "
                  f"{med([r['processes'][0].get('walBytesAtEnd', 0) for r in mine]) / 1048576:.2f} |")
        if not probe:
            continue
        for cell in ids:
            mine = table[cell]
            if not mine or not mine[0]["processes"][0].get("probe"):
                continue
            n = mine[0]["requests"]
            names = sorted({k for r in mine for k in r["processes"][0]["probe"]})
            print(f"\n### {leg.name} / {cell}: per insert, median over {len(mine)} rounds (mean insert {med([r['meanMs'] for r in mine]):.3f} ms)")
            print("| site | count per insert | ms per insert | ms per call |")
            print("| --- | ---: | ---: | ---: |")
            for name in names:
                counts = [r["processes"][0]["probe"].get(name, [0, 0])[0] for r in mine]
                times = [r["processes"][0]["probe"].get(name, [0, 0])[1] for r in mine]
                c, t = med(counts), med(times)
                print(f"| {name} | {c / n:.3f} | {t / n:.4f} | {(t / c if c else 0):.4f} |")
            series = [r["processes"][0]["seriesMs"] for r in mine]
            print("series (mean ms per 100 inserts, median over rounds): " +
                  " ".join(f"{med([s[i] for s in series]):.2f}" for i in range(len(series[0]))))


if __name__ == "__main__":
    main()
