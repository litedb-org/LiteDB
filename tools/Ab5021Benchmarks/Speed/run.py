"""Measure one set on hosted CI: a fresh process per library, round, and API or number of callers. Report-only.

usage: run.py --set small|medium|heavy|lookup|commit|fields|reads|inserts|inserts_durable|scaling|writers --programs DIR --out DIR [--filter REGEX]

A set with the suffix _memory keeps its database files on a RAM disk (Linux only).

DIR holds the built programs v5/, after/ and optionally before/.
"""
import argparse
import json
import os
from pathlib import Path
import platform
import subprocess
import sys
import time

sys.path.insert(0, str(Path(__file__).resolve().parent))
import throughput  # noqa: E402

ROUNDS = 10
CHILD_SECONDS = 300
TOTAL_SECONDS = 45 * 60
LIBRARIES = ("v5", "before", "after")
V6_ONLY = ("generated", "one_sync", "one_sync_lazy")
MEMORY = "_memory"  # suffix: the same set on a RAM disk (Linux only)


def base_set(name):
    return name[:-len(MEMORY)] if name.endswith(MEMORY) else name


def process_order(round_number, document_set, libraries):
    """All libraries of one API run next to each other. Their order rotates, and the API order reverses."""
    apis = {"lookup": ["mapped"], "commit": ["mapped", "one_sync", "one_sync_lazy"], "fields": ["doc"]}.get(document_set, ["doc", "mapped", "generated"])
    if round_number % 2 == 0:
        apis.reverse()
    offset = (round_number - 1) % len(libraries)
    rotated = list(libraries[offset:]) + list(libraries[:offset])
    return [(library, api) for api in apis for library in rotated if library != "v5" or api not in V6_ONLY]


def processes(round_number, name, libraries, pattern):
    """(process name, library, program arguments) of one round, in order."""
    if name in throughput.GROUPS:
        return throughput.processes(round_number, name, libraries)
    return [(f"r{round_number:02}-{library}-{api}", library,
             ["--set", name, "--api", api] + (["--filter", pattern] if pattern else []))
            for library, api in process_order(round_number, name, libraries)]


def main():
    if os.environ.get("GITHUB_ACTIONS") != "true":
        raise RuntimeError("Measurements are restricted to GitHub Actions; do not run locally")
    parser = argparse.ArgumentParser()
    parser.add_argument("--set", required=True)
    parser.add_argument("--programs", required=True, type=Path)
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--filter", default="")
    args = parser.parse_args()
    raw = args.out / "raw"
    raw.mkdir(parents=True, exist_ok=True)
    libraries = [name for name in LIBRARIES if (args.programs / name).is_dir()]
    measured = base_set(args.set)
    concurrent = measured in throughput.GROUPS
    rounds = throughput.ROUNDS if concurrent else ROUNDS
    environment = dict(set=args.set, rounds=rounds, filter=args.filter, platform=platform.platform(), cpuCount=os.cpu_count(),
                       image=os.environ.get("ImageOS"), imageVersion=os.environ.get("ImageVersion"),
                       commits={name: os.environ.get("SPEED_SHA_" + name.upper()) for name in libraries},
                       harnessCommit=os.environ.get("SPEED_SHA_HARNESS"), diskFlush=[], order=[])
    # Optimized code from the first call, as in the Phase 1 gate. Compiled expressions are always optimized.
    child_environment = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    if measured != args.set:
        memory = Path("/dev/shm/litedb-speed")
        memory.mkdir()
        child_environment["TMPDIR"] = str(memory)
    started = time.monotonic()

    def child(name, library, arguments):
        remaining = TOTAL_SECONDS - (time.monotonic() - started)
        if remaining <= 0:
            raise TimeoutError("Measurement budget exceeded")
        program = args.programs / library / ("SpeedV5.dll" if library == "v5" else "SpeedV6.dll")
        command = ["dotnet", str(program), *arguments, "--out", str(raw / f"{name}.json")]
        print(name, flush=True)
        child_started = time.monotonic()
        with (raw / f"{name}.log").open("w", encoding="utf-8") as log:
            try:
                code = subprocess.run(command, env=child_environment, stdout=log, stderr=subprocess.STDOUT,
                                      timeout=min(CHILD_SECONDS, remaining)).returncode
            except subprocess.TimeoutExpired:
                code = "timeout"
        if code:
            print(f"exit code {code}\n" + (raw / f"{name}.log").read_text(encoding="utf-8"), flush=True)
        return code, round(time.monotonic() - child_started, 1)

    def disk_flush(name):
        code, _ = child(name, "after", ["--disk"])
        if code:
            raise RuntimeError(f"{name} failed with exit code {code}")
        environment["diskFlush"].append(json.loads((raw / f"{name}.json").read_text(encoding="utf-8")))

    try:
        disk_flush("disk-start")
        for round_number in range(1, rounds + 1):
            for name, library, arguments in processes(round_number, measured, libraries, args.filter):
                code, seconds = child(name, library, arguments)
                environment["order"].append(dict(process=name, exitCode=code, seconds=seconds))
                # With many callers a failed process is a result to report, not a reason to lose the others.
                if code and not concurrent:
                    raise RuntimeError(f"{name} failed with exit code {code}")
        disk_flush("disk-end")
    finally:
        environment["seconds"] = round(time.monotonic() - started, 1)
        (args.out / "environment.json").write_text(json.dumps(environment, indent=2), encoding="utf-8")


if __name__ == "__main__":
    main()
