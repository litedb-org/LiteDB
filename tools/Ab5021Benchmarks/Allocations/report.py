#!/usr/bin/env python3
"""Merge allocation results into Markdown and CSV. Reads JSON only; runs no workload.

usage: report.py --out DIR [--v5 F]... [--v6 F]... [--before F]... [--attribution F]...

Each --v5/--v6/--before may repeat (one file per process); per scenario the median of all
measured windows across processes is reported, with the observed min and max.
"""
import argparse
import csv
import json
import os
import statistics
from collections import defaultdict

APIS = ("doc", "mapped", "generated")


def load(files):
    """{(entity, scenario, api): {"process": [...per-op], "thread": [...], "ops", "docs", "ms": [...]}}"""
    rows = {}
    identity = []
    for path in files or []:
        with open(path, encoding="utf-8") as handle:
            data = json.load(handle)
        identity.append({k: data.get(k) for k in ("library", "framework", "runtime", "os", "libraryCommit",
                                                    "harnessCommit", "assemblySha256", "tieredCompilation")})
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
    seen = []
    for entity, scenario, _ in rows:
        if (entity, scenario) not in seen:
            seen.append((entity, scenario))
    return seen


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--out", required=True)
    parser.add_argument("--v5", action="append")
    parser.add_argument("--v6", action="append")
    parser.add_argument("--before", action="append")
    parser.add_argument("--attribution", action="append")
    args = parser.parse_args()
    os.makedirs(args.out, exist_ok=True)

    v5, v5_id = load(args.v5)
    v6, v6_id = load(args.v6)
    before, before_id = load(args.before)
    lines = ["# Allocation report", "",
             "Bytes per operation, process-wide (`GC.GetTotalAllocatedBytes(precise: true)`, includes "
             "background writer threads), median of all measured windows. v6 runs with "
             "`DurableCommits=false` (docs/v6-decisions.md D-12). `B/doc` divides by documents read or "
             "written per operation. Ratios are median/median.", ""]
    for label, ids in (("v5", v5_id), ("v6", v6_id), ("before", before_id)):
        for ident in ids:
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
    for source, rows in (("v5", v5), ("v6", v6), ("before", before)):
        for (entity, scenario, api), row in rows.items():
            csv_rows.append({"library": source, "entity": entity, "scenario": scenario, "api": api,
                             "ops": row["ops"], "docsPerOp": row["docs"],
                             "processBytesPerOp": med(row), "processMin": min(row["process"]),
                             "processMax": max(row["process"]), "threadBytesPerOp": med(row, "thread"),
                             "msPerOp": med(row, "ms")})

    if before:
        lines += ["", "## after / before (same job)", "",
                  "| entity | scenario | api | before B/op | after B/op | after/before | after min–max |",
                  "|---|---|---|--:|--:|--:|--:|"]
        for (entity, scenario, api), row in v6.items():
            b = before.get((entity, scenario, api))
            if not b:
                continue
            lines.append(f"| {entity} | {scenario} | {api} | {fmt(med(b))} | {fmt(med(row))} | {ratio(med(row), med(b))} | "
                         f"{fmt(min(row['process']))}–{fmt(max(row['process']))} |")

    for path in args.attribution or []:
        with open(path, encoding="utf-8") as handle:
            attribution = json.load(handle)
        library = attribution["source"].get("library")
        lines += ["", f"## Attribution ({library}, {attribution['source'].get('framework')})", "",
                  "Sampled = GCSampledObjectAllocationHigh buckets (bytes, objects); phases per "
                  "tools/Ab5021Benchmarks/Allocations/Analyzer/Phases.cs.", ""]
        for result in attribution["results"]:
            title = f"{result['api']}/{result['entity']}/{result['scenario']}"
            cats = ", ".join(f"{c['key']} {c['bytesPerOp']:,.0f}" for c in result["byCategory"][:7])
            lines += [f"### {title}", "",
                      f"sampled {result['sampledBytesPerOp']:,.0f} B/op, {result['sampledObjectsPerOp']:,.1f} objects/op; "
                      f"tick {result['tickBytesPerOp']:,.0f} B/op; lost events {result['EventsLost']}", "",
                      f"phases: {cats}", "", "| B/op | objects/op | site :: type |", "|--:|--:|---|"]
            for site in result["bySite"][:12]:
                lines.append(f"| {site['bytesPerOp']:,.0f} | {site['objectsPerOp']:,.2f} | `{site['key']}` |")
            lines.append("")

    with open(os.path.join(args.out, "allocations.md"), "w", encoding="utf-8") as handle:
        handle.write("\n".join(lines) + "\n")
    with open(os.path.join(args.out, "allocations.csv"), "w", newline="", encoding="utf-8") as handle:
        writer = csv.DictWriter(handle, fieldnames=list(csv_rows[0].keys()) if csv_rows else ["library"])
        writer.writeheader()
        writer.writerows(csv_rows)


if __name__ == "__main__":
    main()
