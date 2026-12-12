"""p3-tenure-pressure runner. Report only; hosted runners only (BENCHMARK_SMOKE=1 is a seconds-long start-up proof).

usage: run.py [--smoke] plan.json output-dir name=Tenure.dll [name=Tenure.dll ...]
Every round visits every cell of the plan; the order rotates per round. A failed sample is recorded and counted.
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


def sample(cell, dll, requests):
    root = Path(tempfile.mkdtemp(prefix="litedb-tenure-"))
    env = dict(os.environ, **{k: str(v) for k, v in cell.get("env", {}).items()})
    base = ["dotnet", str(Path(dll).resolve()), None, str(root), cell["lib"], cell["peer"], str(requests)]

    def command(mode, *extra):
        args = base.copy()
        args[2] = mode
        return args + [str(e) for e in extra]
    children = []
    started = time.perf_counter()
    try:
        subprocess.run(command("seed"), check=True, timeout=120, capture_output=True, text=True, env=env)
        workers = range(1 if cell["peer"] == "none" else 2)
        if cell["peer"] == "alternate":
            (root / "turn").write_text("0")
        for worker in workers:
            children.append(subprocess.Popen(command("writer", worker), stdout=subprocess.PIPE,
                                             stderr=subprocess.PIPE, text=True, env=env))
        deadline = time.monotonic() + 180
        while not all((root / f"ready-{i}").exists() for i in workers):
            if time.monotonic() > deadline or any(p.poll() is not None for p in children):
                raise RuntimeError("worker failed before barrier")
            time.sleep(.005)
        release = datetime.datetime.now(datetime.timezone.utc) + datetime.timedelta(milliseconds=250)
        (root / "release").write_text(release.isoformat())
        (root / "release").rename(root / "go")
        deadline = time.monotonic() + 3000
        while not all((root / f"done-{i}.json").exists() for i in workers):
            if time.monotonic() > deadline or any(p.poll() not in (None, 0) for p in children):
                raise RuntimeError("worker failed in measurement or exceeded 3000 seconds")
            time.sleep(.005)
        for child in children:
            stdout, stderr = child.communicate(timeout=120)
            if child.returncode:
                raise RuntimeError(f"exit {child.returncode}: {stdout}{stderr}")
        rows = [json.loads((root / f"done-{i}.json").read_text()) for i in workers]
        peer_writes = rows[1]["peerWrites"] if len(rows) > 1 else 0
        # A capped writer did fewer inserts than asked: verify exactly what it reported.
        verify = command("verify", peer_writes)
        verify[6] = str(rows[0]["completed"])
        subprocess.run(verify, check=True, timeout=1800, capture_output=True, text=True, env=env)
        w = rows[0]
        return dict(meanMs=w["meanMs"], medianMs=w["medianMs"], p90Ms=w["p90Ms"], p99Ms=w["p99Ms"], maxMs=w["maxMs"],
                    verified=True, processes=rows, sampleSeconds=time.perf_counter() - started)
    finally:
        for child in children:
            if child.poll() is None:
                child.kill()
            stdout, stderr = child.communicate()
            if stderr:
                print(stderr[-4000:], file=sys.stderr)
        shutil.rmtree(root, ignore_errors=True)


def sample_four(cell, dll, requests):
    """Four processes, open-work-dispose per request; latency = mean milliseconds per request."""
    root = Path(tempfile.mkdtemp(prefix="litedb-tenure-"))
    env = dict(os.environ, **{k: str(v) for k, v in cell.get("env", {}).items()})
    base = ["dotnet", str(Path(dll).resolve()), None, str(root), cell["lib"], cell["scenario"], str(requests)]

    def command(mode, *extra):
        args = base.copy()
        args[2] = mode
        return args + [str(e) for e in extra]
    children = []
    started = time.perf_counter()
    workers = range(4)
    try:
        subprocess.run(command("seed"), check=True, timeout=120, capture_output=True, text=True, env=env)
        for worker in workers:
            children.append(subprocess.Popen(command("worker", worker), stdout=subprocess.PIPE,
                                             stderr=subprocess.PIPE, text=True, env=env))
        deadline = time.monotonic() + 180
        while not all((root / f"ready-{i}").exists() for i in workers):
            if time.monotonic() > deadline or any(p.poll() is not None for p in children):
                raise RuntimeError("worker failed before barrier")
            time.sleep(.005)
        release = datetime.datetime.now(datetime.timezone.utc) + datetime.timedelta(milliseconds=250)
        (root / "release").write_text(release.isoformat())
        (root / "release").rename(root / "go")
        deadline = time.monotonic() + 900
        while not all((root / f"done-{i}.json").exists() for i in workers):
            if time.monotonic() > deadline or any(p.poll() not in (None, 0) for p in children):
                raise RuntimeError("worker failed in measurement or exceeded 900 seconds")
            time.sleep(.001)
        for child in children:
            stdout, stderr = child.communicate(timeout=60)
            if child.returncode:
                raise RuntimeError(f"exit {child.returncode}: {stdout}{stderr}")
        rows = [json.loads((root / f"done-{i}.json").read_text()) for i in workers]
        subprocess.run(command("verify4", 4), check=True, timeout=300, capture_output=True, text=True, env=env)
        latency = sum(r["milliseconds"] / requests for r in rows) / len(rows)
        slowest = max(r["milliseconds"] / requests for r in rows)
        return dict(meanMs=latency, medianMs=latency, p90Ms=slowest, p99Ms=slowest, maxMs=slowest,
                    verified=True, processes=rows, sampleSeconds=time.perf_counter() - started)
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
    plan = json.loads(Path(args[0]).read_text())
    output = Path(args[1])
    libs = dict(a.split("=", 1) for a in args[2:])
    output.mkdir(parents=True, exist_ok=True)
    cells = plan["cells"]
    missing = sorted({c["lib"] for c in cells} - set(libs))
    if missing:
        raise RuntimeError(f"no binary for {missing}")
    rounds = 1 if smoke else plan["rounds"]
    requests = int(os.environ.get("SMOKE_REQUESTS", "40")) if smoke else plan["requests"]
    rows = []
    for round_id in range(rounds):
        k = round_id % len(cells)
        order = cells[k:] + cells[:k]
        if round_id % 2:
            order = order[::-1]
        for cell in order:
            if round_id >= cell.get("rounds", rounds):
                continue
            name = f"round{round_id}-{cell['id']}.json"
            row = dict(cell, round=round_id, smoke=smoke, plan=plan["name"],
                       requests=min(requests, cell.get("requests", requests)) if smoke else cell.get("requests", requests))
            try:
                run = sample_four if cell.get("kind") == "four" else sample
                row.update(run(cell, libs[cell["lib"]], row["requests"]), failed=False)
                line = f"median {row['medianMs']:.4f} mean {row['meanMs']:.4f} ms ({row['sampleSeconds']:.1f} s)"
            except Exception as error:  # recorded, counted by the summary
                row.update(failed=True, error=describe(error), verified=False)
                line = "FAILED: " + row["error"][:600].replace("\n", " | ")
            (output / name).write_text(json.dumps(row, indent=2) + "\n")
            rows.append(row)
            print(f"{name}: {line}", flush=True)
    (output / "all.json").write_text(json.dumps(rows, indent=2) + "\n")
    failed = sum(r["failed"] for r in rows)
    print(f"{len(rows)} samples, {failed} failed", flush=True)


if __name__ == "__main__":
    main()
