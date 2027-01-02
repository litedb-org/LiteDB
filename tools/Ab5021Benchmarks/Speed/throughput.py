"""Throughput with concurrent callers: the process list for run.py and the tables for report.py. Runs no workload."""
import csv
import json
import statistics

ROUNDS = 5
CALLERS = (1, 16, 256, 1000)
STYLES = ("threads", "pool")
FINDS = ("find_checkpointed", "find_with_log")
INSERTS = ("insert_1_collection", "insert_16_collections")
# name: (workloads, callers, styles, durable commits)
GROUPS = {
    "reads": (FINDS, CALLERS, STYLES, False),
    "inserts": (INSERTS, CALLERS, STYLES, False),
    "inserts_durable": (INSERTS, CALLERS, STYLES, True),
    "writers": (INSERTS + tuple(name + "_rare_checkpoints" for name in INSERTS), (1, 4, 16), ("threads",), False),
    "scaling": (FINDS + tuple(name + "_own_database" for name in FINDS), (1, 2, 4, 16), ("threads",), False),
}


def cells(group):
    workloads, callers, styles, durable = GROUPS[group]
    return [(workload, count, style, durable) for workload in workloads for count in callers for style in styles]


def processes(round_number, group, libraries):
    """(name, library, arguments). All libraries of one cell run next to each other. Their order rotates, the cell order reverses."""
    names = [name for name in libraries if not (GROUPS[group][3] and name == "v5")]  # 5.0.21 has no durable commits
    offset = (round_number - 1) % len(names)
    ordered = cells(group)
    if round_number % 2 == 0:
        ordered.reverse()
    return [(f"r{round_number:02}-{library}-{workload}-{callers}-{style}", library,
             ["--workload", workload, "--callers", str(callers), "--style", style] + (["--durable"] if durable else []))
            for workload, callers, style, durable in ordered for library in names[offset:] + names[:offset]]


def load(directory, environment):
    """{(workload, callers, style): {library: [result per round]}} and the problems no table may hide."""
    rows, problems = {}, []
    for process in environment["order"]:
        round_name, library, workload, callers, style = process["process"].split("-")
        path = directory / "raw" / f"{process['process']}.json"
        if process["exitCode"] != 0 or not path.is_file():
            problems.append(f"{process['process']}: no result, exit code {process['exitCode']}")
            continue
        result = json.loads(path.read_text(encoding="utf-8"))["result"]
        problems += [f"{process['process']}: {text}" for text in result["violations"]]
        rows.setdefault((workload, int(callers), style), {}).setdefault(library, []).append(result)
    return rows, problems


def number(value):
    return f"{value:,.0f}" if value >= 100 else f"{value:.1f}" if value >= 10 else f"{value:.2f}"


def write(directory, environment, compare, ratio):
    rows, problems = load(directory, environment)
    libraries = [name for name in ("v5", "before", "after") if any(name in row for row in rows.values())]
    lines = [f"{environment['rounds']} rounds of {environment['set']}, one process per cell, 5 seconds each. "
             "Operations per second count what finished within the 5 seconds. They and the latencies are medians over the rounds, thread counts are the highest of any round.",
             f"Processors: {environment.get('cpuCount')}. A failed operation is counted below and is not part of the rate or the latency.", ""]
    if problems:
        lines += ["**Processes without a result, or with wrong results:**", ""] + [f"- {text}" for text in problems] + [""]
    table, failures = [], []
    for workload in GROUPS[environment["set"].replace("_memory", "")][0]:
        pairs = [(a, b) for a, b in (("after", "before"), ("after", "v5")) if a in libraries and b in libraries]
        lines += [f"### {workload}", "",
                  "| callers | style | " + " | ".join(f"{name}: ops/s | median us | p99 us | threads" for name in libraries) + " | " +
                  " | ".join(f"ops/s {a} / {b}" for a, b in pairs) + " |",
                  "|--:|---|" + "--:|" * (4 * len(libraries) + len(pairs))]
        for (name, callers, style), row in rows.items():
            if name != workload:
                continue
            line = []
            for library in libraries:
                results = row.get(library, [])
                if not results:
                    line += ["-"] * 4
                    continue
                rates = [r["opsPerSecond"] for r in results]
                spread = f" ({(max(rates) / min(rates) - 1) * 100:.0f}%)" if min(rates) > 0 else ""
                values = dict(opsPerSecond=statistics.median(rates), medianUs=statistics.median(r["medianUs"] for r in results),
                              p99Us=statistics.median(r["p99Us"] for r in results), maxUs=max(r["maxUs"] for r in results),
                              threads=max(r["maxThreads"] for r in results), poolThreads=max(r["maxPoolThreads"] for r in results),
                              succeeded=sum(r["succeeded"] for r in results), failed=sum(sum(r["failures"].values()) for r in results),
                              processorsUsed=statistics.median(r["cpuSeconds"] / r["seconds"] for r in results),
                              lockContentionsPerSecond=statistics.median(r["lockContentions"] / r["seconds"] for r in results),
                              callersWithoutSuccess=max(r["callersWithoutSuccess"] for r in results), rounds=len(results))
                line += [number(values["opsPerSecond"]) + spread, number(values["medianUs"]), number(values["p99Us"]), str(values["threads"])]
                table.append(dict(set=environment["set"], image=environment.get("image"), framework=environment.get("framework"),
                                  workload=workload, callers=callers, style=style, library=library, **values))
                if values["failed"] or values["callersWithoutSuccess"]:
                    reasons = {}
                    for result in results:
                        for reason, count in result["failures"].items():
                            reasons[reason] = reasons.get(reason, 0) + count
                    text = "; ".join(f"{count:,} x {reason.replace('|', '/')}" for reason, count in reasons.items()) or "none"
                    failures.append(f"| {workload} | {callers} | {style} | {library} | {values['succeeded']:,} | {values['failed']:,} | "
                                    f"{values['callersWithoutSuccess']} | {text} |")
            quotients = []
            for a, b in pairs:
                left, right = ([r["opsPerSecond"] for r in row.get(name, [])] for name in (a, b))
                usable = left and len(left) == len(right) and min(left + right) > 0
                quotients.append(ratio(compare(left, right)) if usable else "-")
            lines.append(f"| {callers} | {style} | " + " | ".join(line + quotients) + " |")
        lines.append("")
    if failures:
        lines += ["### Failed operations and callers that never succeeded", "",
                  "| workload | callers | style | library | succeeded | failed | most callers without success | reasons |",
                  "|---|--:|---|---|--:|--:|--:|---|"] + failures + [""]
    with (directory / "throughput.csv").open("w", newline="", encoding="utf-8") as handle:
        writer = csv.DictWriter(handle, fieldnames=list(table[0]) if table else ["set"])
        writer.writeheader()
        writer.writerows(table)
    return lines, problems
