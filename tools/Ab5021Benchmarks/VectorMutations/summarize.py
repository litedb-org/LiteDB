#!/usr/bin/env python3
"""Median milliseconds per operation of each scenario, and candidate/baseline ratios.

Report only: prints a Markdown table for one results directory and writes summary.json
next to the results. A directory holds candidate.json/baseline.json (one repetition) or
candidate-r<N>.json/baseline-r<N>.json (interleaved repetitions). Per repetition the
median over rounds is taken; ratios pair repetition N of both variants, which ran
back to back. Applies no threshold.
"""
import json
import re
import statistics
import sys
from pathlib import Path


def load(path):
    data = json.loads(path.read_text())
    rows = {}
    for sample in data["samples"]["samples"]:
        rows.setdefault(sample["scenario"], []).append(sample["milliseconds"] / sample["operations"])
    flagged = data["samples"]["deferred"] or any(s["deferredRepair"] for s in data["samples"]["samples"])
    return data, rows, flagged


def repetitions(directory, variant):
    single = directory / f"{variant}.json"
    if single.exists():
        return {1: load(single)}
    found = {}
    for path in directory.glob(f"{variant}-r*.json"):
        match = re.fullmatch(rf"{variant}-r(\d+)\.json", path.name)
        if match:
            found[int(match.group(1))] = load(path)
    return dict(sorted(found.items()))


def spread(values):
    return {"median": statistics.median(values), "min": min(values), "max": max(values)}


def main(directory):
    directory = Path(directory)
    candidate = repetitions(directory, "candidate")
    if not candidate:
        print("No candidate results: the measurement did not complete.")
        return
    baseline = repetitions(directory, "baseline")
    data = next(iter(candidate.values()))[0]
    print(f"### {data['count']} vectors, {data['dimensions']}-D {data.get('metric', 'Euclidean')}, "
          f"{data['operations']} ops x {data['rounds']} rounds, {len(candidate)} interleaved repetition(s), "
          f"{data['framework']} on {data['os']}")
    for name, runs in (("Candidate", candidate), ("Baseline", baseline)):
        for rep, (meta, _, flagged) in runs.items():
            print(f"- {name} r{rep} `{meta['candidateCommit']}`: deferred repair {flagged}, "
                  f"hidden-vector reports {meta['hiddenVectorReports']}.")
    print()
    print("| scenario | candidate ms/op median [min-max of reps] | baseline ms/op median [min-max] "
          "| paired ratio median [min-max] | worst round ms/op cand / base |")
    print("| --- | ---: | ---: | ---: | ---: |")
    summary = {"count": data["count"], "dimensions": data["dimensions"], "metric": data.get("metric", "Euclidean"),
               "framework": data["framework"], "os": data["os"], "repetitions": len(candidate),
               "candidate": {rep: {"commit": m["candidateCommit"], "deferred": f, "hidden": m["hiddenVectorReports"]}
                             for rep, (m, _, f) in candidate.items()},
               "baseline": {rep: {"commit": m["candidateCommit"], "deferred": f, "hidden": m["hiddenVectorReports"]}
                            for rep, (m, _, f) in baseline.items()},
               "scenarios": {}}
    for scenario in next(iter(candidate.values()))[1]:
        cand = {rep: statistics.median(rows[scenario]) for rep, (_, rows, _) in candidate.items()}
        base = {rep: statistics.median(rows[scenario]) for rep, (_, rows, _) in baseline.items()}
        cand_worst = max(max(rows[scenario]) for _, rows, _ in candidate.values())
        base_worst = max((max(rows[scenario]) for _, rows, _ in baseline.values()), default=None)
        ratios = [cand[rep] / base[rep] for rep in cand if rep in base and base[rep] > 0]
        entry = {"candidate": spread(list(cand.values())), "candidateWorstRound": cand_worst}
        cell_c = f"{entry['candidate']['median']:.3f} [{entry['candidate']['min']:.3f}-{entry['candidate']['max']:.3f}]"
        cell_b = cell_r = "-"
        if base:
            entry["baseline"] = spread(list(base.values()))
            entry["baselineWorstRound"] = base_worst
            cell_b = f"{entry['baseline']['median']:.3f} [{entry['baseline']['min']:.3f}-{entry['baseline']['max']:.3f}]"
        if ratios:
            entry["pairedRatio"] = spread(ratios)
            cell_r = f"{entry['pairedRatio']['median']:.2f} [{entry['pairedRatio']['min']:.2f}-{entry['pairedRatio']['max']:.2f}]"
        worst = f"{cand_worst:.3f} / {base_worst:.3f}" if base_worst is not None else f"{cand_worst:.3f} / -"
        print(f"| {scenario} | {cell_c} | {cell_b} | {cell_r} | {worst} |")
        summary["scenarios"][scenario] = entry
    print()
    (directory / "summary.json").write_text(json.dumps(summary, indent=2))


if __name__ == "__main__":
    main(sys.argv[1] if len(sys.argv) > 1 else "results")
