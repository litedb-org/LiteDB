"""S8 request measurement (p5-linger design v2.3 section 11 and the S8 row). Section 11.3 rows; S8 gate on reads.

Process startup, warm-up, seeding, retained-connection opens and verification are untimed.
One job runs every cell; each round visits every cell, and the configurations of a cell run
back to back in an order that rotates per round and reverses in the second repetition.
A failed sample is recorded (with its error) and the leg continues; the audit counts it.
"""
import datetime
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time

# perf-3145 (apples to apples): v6 DurableCommits=false ("nd-" prefix) against 5.0.21 at the default
# linger 1000 and with linger off; the durable rows stay as report-only context.
INTERVALS = [1000]
LINGERS = [f"linger{ms}" for ms in INTERVALS]
ONE = ["v5", "linger0", *LINGERS, "nd-linger0", *[f"nd-{c}" for c in LINGERS]]
FOUR = ["v5", "linger0", *LINGERS, "nd-linger0", *[f"nd-{c}" for c in LINGERS]]
PAIR = ["pair-v5", *[f"pair-{c}" for c in LINGERS], "nd-pair-linger0", *[f"nd-pair-{c}" for c in LINGERS]]
PEERS = ["none", "open-idle", "request-linger0", *[f"request-{c}" for c in LINGERS]]
PROBES = ["probe-plain", "probe-encrypted"]


def cell(kind, scenario, config, processes, requests, slots=None):
    return dict(kind=kind, scenario=scenario, config=config, processCount=processes,
                slots=slots or processes, requests=requests)


def groups():
    """Each inner list is one comparison group: its members run adjacently in every round."""
    out = []
    for scenario in ("read", "insert", "mixed"):
        writes = scenario != "read"
        out.append([cell("one", scenario, c, 1, 100 if writes else 200) for c in ONE])
        out.append([cell("four", scenario, c, 4, 20 if writes else 50) for c in FOUR])
    for scenario in ("read", "insert"):
        out.append([cell("pair", scenario, c, 2, 50 if scenario == "insert" else 100) for c in PAIR])
    out.append([cell("writer", "insert", f"writer-{p}", 1 if p == "none" else 2, 2000, slots=1) for p in PEERS])
    out.append([cell("probe", "probe", c, 1, 2000) for c in PROBES])
    # A later slice can re-run some kinds only (BENCHMARK_KINDS="pair,writer"); the plan is otherwise unchanged.
    kinds = os.environ.get("BENCHMARK_KINDS")
    if kinds:
        wanted = set(kinds.split(","))
        out = [g for g in out if g[0]["kind"] in wanted]
    return out


def rotate(items, round_id, repetition):
    k = round_id % len(items)
    order = items[k:] + items[:k]
    return order[::-1] if repetition == 2 else order


def runner_for(config, v5, v6):
    return v5 if config in ("v5", "pair-v5") else v6


def sample(c, v5, v6, smoke):
    root = Path(tempfile.mkdtemp(prefix="litedb-s8-"))
    nondurable = c["config"].startswith("nd-")
    config = c["config"][3:] if nondurable else c["config"]
    env = dict(os.environ, BENCHMARK_NONDURABLE="1" if nondurable else "0")
    runner = str(Path(runner_for(config, v5, v6)).resolve())
    base = ["dotnet", runner, None, str(root), c["scenario"], str(c["slots"]), str(c["requests"]), config]
    def command(mode, *extra):
        args = base.copy()
        args[2] = mode
        return args + [str(e) for e in extra]
    children = []
    started = time.perf_counter()
    try:
        if c["kind"] == "probe":
            subprocess.run(command("probe"), check=True, timeout=300, capture_output=True, text=True, env=env)
            row = json.loads((root / "done-0.json").read_text())
            return dict(latencyMs=row["meanMs"], medianMs=row["medianMs"], p90Ms=row["p90Ms"], p99Ms=row["p99Ms"],
                        verified=True, processes=[row], sampleSeconds=time.perf_counter() - started)
        subprocess.run(command("seed"), check=True, timeout=120, capture_output=True, text=True, env=env)
        mode = "writer" if c["kind"] == "writer" else "worker"
        workers = range(c["processCount"])
        if c["kind"] == "pair":
            (root / "turn").write_text("0")
        for worker in workers:
            children.append(subprocess.Popen(command(mode, worker), stdout=subprocess.PIPE,
                                             stderr=subprocess.PIPE, text=True, env=env))
        deadline = time.monotonic() + 180
        while not all((root / f"ready-{i}").exists() for i in workers):
            if time.monotonic() > deadline or any(p.poll() is not None for p in children):
                raise RuntimeError("worker failed before barrier")
            time.sleep(.005)
        deadline = time.monotonic() + 600
        start = time.perf_counter()
        release = datetime.datetime.now(datetime.timezone.utc) + datetime.timedelta(milliseconds=250)
        (root / "release").write_text(release.isoformat())
        (root / "release").rename(root / "go")
        while not all((root / f"done-{i}.json").exists() for i in workers):
            if time.monotonic() > deadline or any(p.poll() not in (None, 0) for p in children):
                raise RuntimeError("worker failed in measurement or exceeded 600 seconds")
            time.sleep(.001)
        elapsed = (time.perf_counter() - start) * 1000
        for child in children:
            stdout, stderr = child.communicate(timeout=60)
            if child.returncode:
                raise RuntimeError(f"exit {child.returncode}: {stdout}{stderr}")
        rows = [json.loads((root / f"done-{i}.json").read_text()) for i in workers]
        events = sorted([(r["start"], 1) for r in rows] + [(r["end"], -1) for r in rows])
        active = peak = 0
        for _, delta in events:
            active += delta
            peak = max(peak, active)
        subprocess.run(command("verify"), check=True, timeout=180, capture_output=True, text=True, env=env)
        result = dict(peakOverlappingWorkers=peak, warmupRequests=10, verified=True, processes=rows)
        if c["kind"] == "writer":
            w = rows[0]
            result.update(latencyMs=w["meanMs"], medianMs=w["medianMs"], p90Ms=w["p90Ms"], p99Ms=w["p99Ms"],
                          maxMs=w["maxMs"], peerRequests=rows[1]["peerRequests"] if len(rows) > 1 else 0)
        else:
            result.update(latencyMs=sum(r["milliseconds"] / c["requests"] for r in rows) / len(rows),
                          wallMsPerRequest=max(0, elapsed - 250) / (c["requests"] * c["slots"]))
        result["sampleSeconds"] = time.perf_counter() - started
        return result
    finally:
        for child in children:
            if child.poll() is None:
                child.kill()
            stdout, stderr = child.communicate()
            if stderr:
                print(stderr[-4000:], file=sys.stderr)
        shutil.rmtree(root, ignore_errors=True)


def describe(error):
    text = str(error)
    if isinstance(error, subprocess.CalledProcessError):
        text += "\n" + (error.stdout or "")[-2000:] + (error.stderr or "")[-6000:]
    return text[-8000:]


def main():
    smoke = sys.argv[1] == "--smoke"
    args = sys.argv[2:] if smoke else sys.argv[1:]
    if smoke:
        os.environ["BENCHMARK_SMOKE"] = "1"
    elif os.environ.get("GITHUB_ACTIONS") != "true":
        raise RuntimeError("No local benchmarks")
    v5, v6, directory = args
    output = Path(directory)
    output.mkdir(parents=True, exist_ok=True)
    plan = groups()
    # S8: three rounds per repetition, two repetitions (order reversed); the workflow runs three such jobs per OS.
    repetitions, rounds = ((1,), 1) if smoke else ((1, 2), 3)
    if smoke:
        # Seconds-long start-up proof: one member of most groups, tiny counts. Not a measurement.
        pick = {("one", "insert"): ONE, ("one", "read"): ["linger0", "nd-linger1000"], ("four", "mixed"): ["nd-linger1000"],
                ("pair", "insert"): PAIR, ("writer", "insert"): ["writer-open-idle", "writer-request-linger1000"],
                ("probe", "probe"): ["probe-encrypted"]}
        plan = [[dict(c, requests=min(c["requests"], 50 if c["kind"] in ("writer", "probe") else 3)) for c in g
                 if pick[(c["kind"], c["scenario"])] is None or c["config"] in pick[(c["kind"], c["scenario"])]]
                for g in plan if (g[0]["kind"], g[0]["scenario"]) in pick]
    rows = []
    for repetition in repetitions:
        for round_id in range(rounds):
            for group in plan:
                for c in rotate(group, round_id, repetition):
                    name = f"rep{repetition}-round{round_id}-{c['kind']}-{c['scenario']}-{c['config']}.json"
                    row = dict(c, repetition=repetition, round=round_id, smoke=smoke)
                    try:
                        row.update(sample(c, v5, v6, smoke), failed=False)
                        line = f"{row['latencyMs']:.4f} ms ({row['sampleSeconds']:.1f} s)"
                    except Exception as error:  # recorded, counted by the audit
                        row.update(failed=True, error=describe(error), verified=False)
                        line = "FAILED: " + row["error"][:300].replace("\n", " | ")
                    (output / name).write_text(json.dumps(row, indent=2) + "\n")
                    rows.append(row)
                    print(f"{name}: {line}", flush=True)
    (output / "all.json").write_text(json.dumps(rows, indent=2) + "\n")
    failed = sum(r["failed"] for r in rows)
    print(f"{len(rows)} samples, {failed} failed", flush=True)


if __name__ == "__main__":
    main()
