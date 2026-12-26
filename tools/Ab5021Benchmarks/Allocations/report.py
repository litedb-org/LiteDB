#!/usr/bin/env python3
"""Merge allocation results into Markdown and CSV. Reads JSON only; runs no workload.

usage: report.py --out DIR [--v5 F]... [--v6 F]... [--before F]... [--legacy F]... [--attribution F]...

Each --v5/--v6/--before/--legacy may repeat (one file per API and process); per scenario the median of all
measured windows across processes is reported. --legacy is the v6 library writing BSON
(CompactStorage=Legacy) instead of the default Auto.
"""
import argparse
import csv
import json
import os
import statistics
from collections import defaultdict

APIS = ("doc", "mapped", "generated")
PHASES = ("mapping", "linq", "expression", "client", "query-plan", "query-pipe", "index", "data-blocks", "codec", "pages",
          "transaction", "commit", "engine-op", "bson-model", "caller-expression-tree", "caller")


def load(files):
    """{(entity, scenario, api): {"process": [...per-op], "thread": [...], "ops", "docs", "ms": [...]}}"""
    rows = {}
    identity = []
    for path in files or []:
        with open(path, encoding="utf-8") as handle:
            data = json.load(handle)
        identity.append({k: data.get(k) for k in ("library", "framework", "runtime", "os", "libraryCommit",
                                                    "harnessCommit", "assemblySha256", "tieredCompilation", "storage")})
        for item in data["items"]:
            key = (item["entity"], item["scenario"], item["api"])
            row = rows.setdefault(key, {"process": [], "thread": [], "ms": [], "ops": item["ops"],
                                        "docs": item["docsPerOp"]})
            for run in item["runs"]:
                row["process"].append(run["processBytes"] / item["ops"])
                row["thread"].append(run["threadBytes"] / item["ops"])
                row["ms"].append(run["milliseconds"] / item["ops"])
    return rows, identity


def med(row, field="process"):
    return statistics.median(row[field]) if row and row[field] else None


def fmt(value):
    if value is None:
        return "–"
    return f"{value:,.0f}"


def ratio(a, b):
    if a is None or b is None or b == 0:
        return "–"
    return f"{a / b:.2f}"


def scenario_order(rows):
    return list(dict.fromkeys((entity, scenario) for entity, scenario, _ in rows))


def delta(after, before):
    """Median over windows of the per-window difference. Window i of process p is the same work on both sides."""
    if not after or not before or len(after["process"]) != len(before["process"]):
        return None
    return statistics.median(x - y for x, y in zip(after["process"], before["process"]))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--out", required=True)
    parser.add_argument("--v5", action="append")
    parser.add_argument("--v6", action="append")
    parser.add_argument("--before", action="append")
    parser.add_argument("--legacy", action="append")
    parser.add_argument("--attribution", action="append")
    args = parser.parse_args()
    os.makedirs(args.out, exist_ok=True)

    v5, v5_id = load(args.v5)
    v6, v6_id = load(args.v6)
    before, before_id = load(args.before)
    legacy, legacy_id = load(args.legacy)
    lines = ["# Allocation report", "",
             "Bytes per operation, process-wide (`GC.GetTotalAllocatedBytes(precise: true)`, includes "
             "background writer threads), median of all measured windows. v6 runs with "
             "`DurableCommits=false` (docs/v6-decisions.md D-12). `B/doc` divides by documents read or "
             "written per operation. Ratios are median/median.", ""]
    for label, ids in (("v5", v5_id), ("v6", v6_id), ("before", before_id), ("legacy", legacy_id)):
        for ident in {json.dumps(i, sort_keys=True): i for i in ids}.values():
            lines.append(f"- {label}: `{json.dumps(ident)}`")
    lines.append("")

    csv_rows = []
    order = scenario_order({**v5, **v6})
    lines += ["## v5.0.21 vs v6, per API", "",
              "| entity | scenario | docs/op | doc v5 | doc v6 | v6/v5 | mapped v5 | mapped v6 | v6/v5 | generated v6 | gen/mapped v6 | doc B/doc v6 |",
              "|---|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|"]
    for entity, scenario in order:
        d5, d6 = med(v5.get((entity, scenario, "doc"))), med(v6.get((entity, scenario, "doc")))
        m5, m6 = med(v5.get((entity, scenario, "mapped"))), med(v6.get((entity, scenario, "mapped")))
        g6 = med(v6.get((entity, scenario, "generated")))
        any_row = v6.get((entity, scenario, "doc")) or v6.get((entity, scenario, "mapped")) or v5.get((entity, scenario, "doc"))
        docs = any_row["docs"] if any_row else 0
        per_doc = fmt(d6 / docs) if d6 is not None and docs > 1 else ""
        lines.append(f"| {entity} | {scenario} | {docs} | {fmt(d5)} | {fmt(d6)} | {ratio(d6, d5)} | {fmt(m5)} | "
                     f"{fmt(m6)} | {ratio(m6, m5)} | {fmt(g6)} | {ratio(g6, m6)} | {per_doc} |")
    for source, rows in (("v5", v5), ("v6", v6), ("before", before), ("v6-bson", legacy)):
        for (entity, scenario, api), row in rows.items():
            csv_rows.append({"library": source, "entity": entity, "scenario": scenario, "api": api,
                             "ops": row["ops"], "docsPerOp": row["docs"],
                             "processBytesPerOp": med(row), "processMin": min(row["process"]),
                             "processMax": max(row["process"]), "threadBytesPerOp": med(row, "thread"),
                             "msPerOp": med(row, "ms")})

    lines += ["", "## Mapping cost, v6 (B/op)", "",
              "Difference to the `doc` row of the same work: identical index shape in every process. For reads by "
              "LINQ it includes building and translating the lambda.", "",
              "| entity | scenario | doc | mapped - doc | generated - doc | generated - mapped | (mapped - doc) / mapped |",
              "|---|---|--:|--:|--:|--:|--:|"]
    for entity, scenario in order:
        rows = [v6.get((entity, scenario, api)) for api in APIS]
        if not all(rows):
            continue
        mapped, generated = delta(rows[1], rows[0]), delta(rows[2], rows[0])
        lines.append(f"| {entity} | {scenario} | {fmt(med(rows[0]))} | {fmt(mapped)} | {fmt(generated)} | "
                     f"{fmt(delta(rows[2], rows[1]))} | {max(0, mapped) / med(rows[1]):.1%} |")

    if legacy:
        lines += ["", "## Default storage (Auto, compact where it saves bytes) vs BSON storage, v6 (B/op)", "",
                  "| entity | scenario | api | BSON storage | default storage | default/BSON |", "|---|---|---|--:|--:|--:|"]
        for (entity, scenario, api), row in legacy.items():
            current = v6.get((entity, scenario, api))
            lines.append(f"| {entity} | {scenario} | {api} | {fmt(med(row))} | {fmt(med(current))} | {ratio(med(current), med(row))} |")

    if before:
        lines += ["", "## after / before (same job)", "",
                  "| entity | scenario | api | before B/op | after B/op | difference | after/before |",
                  "|---|---|---|--:|--:|--:|--:|"]
        for (entity, scenario, api), row in v6.items():
            b = before.get((entity, scenario, api))
            if not b:
                continue
            lines.append(f"| {entity} | {scenario} | {api} | {fmt(med(b))} | {fmt(med(row))} | "
                         f"{fmt(delta(row, b))} | {ratio(med(row), med(b))} |")

    attributions = []
    for path in args.attribution or []:
        with open(path, encoding="utf-8") as handle:
            attributions.append(json.load(handle))
    for library in dict.fromkeys(a["source"].get("library") for a in attributions):
        results = [r for a in attributions if a["source"].get("library") == library for r in a["results"]]
        phases = list(dict.fromkeys(p for p in PHASES))
        lines += ["", f"## Where the bytes go ({library})", "",
                  "Share of each phase in the traced bytes (Analyzer/Phases.cs), and estimated objects per operation.", "",
                  "| entity | scenario | api | ticks | objects/op | " + " | ".join(phases) + " |",
                  "|---|---|---|--:|--:|" + "--:|" * len(phases)]
        for r in results:
            shares = {p["key"]: p["share"] for p in r["byPhase"]}
            lines.append(f"| {r['entity']} | {r['scenario']} | {r['api']} | {r['ticks']:,.0f} | {r['objectsPerOp']:,.0f} | " +
                         " | ".join(f"{shares.get(p, 0):.0%}" for p in phases) + " |")
        for result in results:
            lines += ["", f"### {library} {result['api']}/{result['entity']}/{result['scenario']}", "",
                      f"{result['tickBytesPerOp']:,.0f} B/op traced, {result['ticks']:,.0f} ticks, lost events {result['EventsLost']}",
                      "", "| B/op | objects/op | site :: type |", "|--:|--:|---|"]
            for site in result["bySite"][:12]:
                lines.append(f"| {site['bytesPerOp']:,.0f} | {site['objectsPerOp']:,.2f} | `{site['key']}` |")

    with open(os.path.join(args.out, "allocations.md"), "w", encoding="utf-8") as handle:
        handle.write("\n".join(lines) + "\n")
    with open(os.path.join(args.out, "allocations.csv"), "w", newline="", encoding="utf-8") as handle:
        writer = csv.DictWriter(handle, fieldnames=list(csv_rows[0].keys()) if csv_rows else ["library"])
        writer.writeheader()
        writer.writerows(csv_rows)


if __name__ == "__main__":
    main()
