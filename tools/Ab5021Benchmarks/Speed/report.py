"""Merge speed results into Markdown and CSV. Reads JSON only; runs no workload.

usage: report.py DIR      (DIR holds environment.json and raw/, written by run.py)

A round's value is the median of the process's windows. Tables show the median over rounds and compare medians.
The bounds are the most extreme quotients single rounds allow. They are not confidence intervals.
"""
import csv
import json
import re
import statistics
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import throughput  # noqa: E402

APIS = ("doc", "mapped", "generated", "one_sync", "one_sync_lazy")
NOISE, CONSISTENT, SEPARATE = "~", "*", ""
LEGEND = (f"No mark: the slowest round of one side is faster than the fastest round of the other. `{CONSISTENT}`: the ranges "
          f"overlap, but all rounds, compared pairwise, agree on the direction. `{NOISE}`: within the noise.")


def load(directory, rounds):
    """{(library, api): {scenario: {"rounds": [us per operation], "ops", "windowMs", ...per operation}}}"""
    rows = {}
    for path in sorted((directory / "raw").glob("r*.json")):
        round_number, library, api = re.fullmatch(r"r(\d+)-(\w+)-(\w+)", path.stem).groups()
        data = json.loads(path.read_text(encoding="utf-8"))
        for item in data["scenarios"]:
            row = rows.setdefault((library, api), {}).setdefault(item["scenario"], {
                "rounds": {}, "ops": item["ops"], "windowMs": [], "jitted": [], "jitUs": [], "bytes": [], "logBytes": []})
            windows = item["windows"]
            if not windows or any(w["milliseconds"] <= 0 for w in windows):
                raise ValueError(f"No valid windows: {path.name} {item['scenario']}")
            row["rounds"][int(round_number)] = statistics.median(w["milliseconds"] for w in windows) * 1000 / item["ops"]
            row["windowMs"] += [w["milliseconds"] for w in windows]
            row["jitted"] += [w["jittedMethods"] / item["ops"] for w in windows]
            row["jitUs"] += [w["jitMilliseconds"] * 1000 / item["ops"] for w in windows]
            row["bytes"] += [w["allocatedBytes"] / item["ops"] for w in windows]
            row["logBytes"] += [w.get("logBytes", 0) / item["ops"] for w in windows]
    for key, scenarios in rows.items():
        for scenario, row in scenarios.items():
            if sorted(row["rounds"]) != list(range(1, rounds + 1)):
                raise ValueError(f"Expected rounds 1..{rounds}: {key} {scenario}: {sorted(row['rounds'])}")
            row["rounds"] = [row["rounds"][n] for n in range(1, rounds + 1)]
    return rows


def compare(a, b):
    """a relative to b: ratio of medians, extreme quotients, and whether the difference exceeds the noise."""
    low, high = min(a) / max(b), max(a) / min(b)
    pairs = [x / y for x, y in zip(a, b)]
    if low > 1 or high < 1:
        mark = SEPARATE
    elif all(p > 1 for p in pairs) or all(p < 1 for p in pairs):
        mark = CONSISTENT
    else:
        mark = NOISE
    return dict(ratio=statistics.median(a) / statistics.median(b), low=low, high=high, mark=mark)


def comparisons(rows):
    """(label, numerator, denominator) for every pair of processes the report compares."""
    result = []
    for api in APIS:
        if ("after", api) in rows and ("before", api) in rows:
            result.append(("after / before", ("after", api), ("before", api)))
        if ("after", api) in rows and ("v5", api) in rows:
            result.append(("after / 5.0.21", ("after", api), ("v5", api)))
    for api in ("one_sync", "one_sync_lazy"):
        if ("after", api) in rows and ("v5", "mapped") in rows:
            result.append((f"{api} / mapped", ("after", api), ("after", "mapped")))
            result.append((f"{api} / 5.0.21 mapped", ("after", api), ("v5", "mapped")))
    if ("after", "generated") in rows and ("after", "mapped") in rows:
        result.append(("generated / mapped", ("after", "generated"), ("after", "mapped")))
        if ("v5", "mapped") in rows:
            result.append(("generated / 5.0.21 mapped", ("after", "generated"), ("v5", "mapped")))
    return result


def number(value):
    return f"{value:,.0f}" if value >= 100 else f"{value:.1f}" if value >= 10 else f"{value:.2f}"


def ratio(cell):
    return f"{cell['ratio']:.2f} [{cell['low']:.2f}-{cell['high']:.2f}]{' ' + cell['mark'] if cell['mark'] else ''}"


def heading(environment):
    """What every report starts with: where it ran and what the marks mean."""
    title = f"{environment['set']} / {environment.get('image') or environment['platform']} / {environment.get('framework', '')}"
    flushes = "; ".join(f"median {number(x['medianUs'])}, p99 {number(x['p99Us'])}" for x in environment.get("diskFlush", []))
    return [f"## Speed report: {title}", "", f"Commits: {json.dumps(environment['commits'])}",
            f"Append 8 KB and flush to the disk, microseconds, before and after the measurement: {flushes or 'not measured'}.", "", LEGEND, ""]


def write(directory, environment, rows):
    lines = heading(environment) + [
             f"{environment['rounds']} rounds, one process per library, API and round. Microseconds per operation, median (spread = max/min - 1).", ""]
    table = []
    pairs = comparisons(rows)
    for api in APIS:
        libraries = [name for name in ("v5", "before", "after") if (name, api) in rows]
        if not libraries:
            continue
        mine = [pair for pair in pairs if pair[1][1] == api]
        lines += [f"### {api}", "", "| scenario | ops per loop | shortest loop ms | " + " | ".join(libraries) + " | " +
                  " | ".join(label for label, _, _ in mine) + " |",
                  "|---|" + "--:|" * (2 + len(libraries) + len(mine))]
        for scenario in rows[(libraries[-1], api)]:
            cells = [rows[(name, api)][scenario] for name in libraries]
            values = [f"{number(statistics.median(c['rounds']))} ({(max(c['rounds']) / min(c['rounds']) - 1) * 100:.0f}%)" for c in cells]
            quotients = []
            for label, a, b in mine:
                cell = compare(rows[a][scenario]["rounds"], rows[b][scenario]["rounds"])
                quotients.append(ratio(cell))
                table.append(dict(set=environment["set"], image=environment.get("image"), framework=environment.get("framework"), api=api,
                                  scenario=scenario, comparison=label, us=statistics.median(rows[a][scenario]["rounds"]),
                                  baselineUs=statistics.median(rows[b][scenario]["rounds"]), **cell))
            lines.append(f"| {scenario} | {cells[0]['ops']:,} | {min(min(c['windowMs']) for c in cells):.0f} | " +
                         " | ".join(values + quotients) + " |")
        lines.append("")
    measured = environment["set"].replace("_memory", "")
    if measured == "lookup":
        lines += phases(rows)
    if measured == "commit":
        lines += log_growth(rows)
    (directory / "report.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    with (directory / "report.csv").open("w", newline="", encoding="utf-8") as handle:
        writer = csv.DictWriter(handle, fieldnames=["set", "image", "framework", "api", "scenario", "comparison", "us", "baselineUs",
                                                    "ratio", "low", "high", "mark"])
        writer.writeheader()
        writer.writerows(table)
    return "\n".join(lines) + "\n"


def phases(rows):
    lines = ["### Compiled methods", "", "Methods the runtime compiled per operation, the time that took, and allocated bytes.", "",
             "| library | scenario | us | methods | compile us (JIT) | bytes |", "|---|---|--:|--:|--:|--:|"]
    for (library, _), scenarios in rows.items():
        for scenario, row in scenarios.items():
            lines.append(f"| {library} | {scenario} | {number(statistics.median(row['rounds']))} | {statistics.median(row['jitted']):.2f} | "
                         f"{number(statistics.median(row['jitUs']))} | {number(statistics.median(row['bytes']))} |")
    return lines + [""]


def log_growth(rows):
    lines = ["### Log growth", "", "Kilobytes written to the log per operation.", "", "| library | scenario | KB |", "|---|---|--:|"]
    for (library, api), scenarios in rows.items():
        lines += [f"| {library} {api} | {scenario} | {statistics.median(row['logBytes']) / 1024:.1f} |"
                  for scenario, row in scenarios.items() if scenario.endswith("_no_checkpoint")]
    return lines + [""]


def write_throughput(directory, environment):
    lines, problems = throughput.write(directory, environment, compare, ratio)
    text = "\n".join(heading(environment) + lines) + "\n"
    (directory / "report.md").write_text(text, encoding="utf-8")
    return text, problems


def main():
    directory = Path(sys.argv[1])
    environment = json.loads((directory / "environment.json").read_text(encoding="utf-8"))
    raw = sorted((directory / "raw").glob("r*.json"))
    environment["framework"] = json.loads(raw[0].read_text(encoding="utf-8"))["identity"]["runtime"] if raw else ""
    if environment["set"].replace("_memory", "") not in throughput.GROUPS:
        print(write(directory, environment, load(directory, environment["rounds"])))
        return
    text, problems = write_throughput(directory, environment)
    print(text)
    if problems:
        sys.exit("Processes failed or returned wrong results; see the report.")


if __name__ == "__main__":
    main()
