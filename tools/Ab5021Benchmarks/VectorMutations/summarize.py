#!/usr/bin/env python3
"""Median milliseconds per operation of each scenario, and candidate/baseline ratios.

Report only: prints a Markdown table for one results directory (candidate.json and,
when a baseline was measured, baseline.json). Applies no threshold.
"""
import json
import statistics
import sys
from pathlib import Path


def medians(path):
    data = json.loads(path.read_text())
    rows = {}
    for sample in data["samples"]["samples"]:
        rows.setdefault(sample["scenario"], []).append(sample["milliseconds"] / sample["operations"])
    flagged = data["samples"]["deferred"] or any(s["deferredRepair"] for s in data["samples"]["samples"])
    return data, {name: statistics.median(values) for name, values in rows.items()}, flagged


def main(directory):
    candidate_path = Path(directory) / "candidate.json"
    if not candidate_path.exists():
        print("No candidate.json: the measurement did not complete.")
        return
    data, candidate, flagged = medians(candidate_path)
    baseline_path = Path(directory) / "baseline.json"
    baseline = medians(baseline_path) if baseline_path.exists() else None
    print(f"### {data['count']} vectors, {data['dimensions']}-D, {data['operations']} ops x {data['rounds']} rounds, "
          f"{data['framework']} on {data['os']}")
    print(f"Candidate `{data['candidateCommit']}`: deferred repair {flagged}, "
          f"hidden-vector reports {data['hiddenVectorReports']}.")
    if baseline:
        print(f"Baseline `{baseline[0]['candidateCommit']}`: deferred repair {baseline[2]}.")
    print()
    print("| scenario | candidate ms/op (median) | baseline ms/op (median) | ratio |")
    print("| --- | ---: | ---: | ---: |")
    for name, value in candidate.items():
        base = baseline[1].get(name) if baseline else None
        ratio = f"{value / base:.2f}" if base else "-"
        print(f"| {name} | {value:.3f} | {base:.3f} |" if base else f"| {name} | {value:.3f} | - |", ratio, "|")
    print()


if __name__ == "__main__":
    main(sys.argv[1] if len(sys.argv) > 1 else "results")
