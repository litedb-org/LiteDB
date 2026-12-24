#!/usr/bin/env python3
"""Produce real 5.0.21 indexes, migrate them, and verify the downgrade barrier. Then let 5.0.21 go on with
databases whose first open by the current engine was killed, and verify that no commit is lost."""
import pathlib
import subprocess
import tempfile

root = pathlib.Path(__file__).resolve().parent.parent
projects = root / "tools" / "IndexCompatibility"
TIMEOUT = 600


def run(engine, mode, *arguments, killed=False, build=True):
    result = subprocess.run([
        "dotnet", "run", "--project", str(projects / engine / (engine + ".csproj")),
        "--configuration", "Release", *(["-p:TestingEnabled=true"] if build else ["--no-build"]), "--", mode, *map(str, arguments),
    ], cwd=root, timeout=TIMEOUT, check=not killed, stdout=subprocess.PIPE if killed else None, text=True)
    # A process that ends itself says so first: an unhandled exception also exits with an error.
    if killed and (result.returncode == 0 or "killed" not in result.stdout.split()):
        raise SystemExit(f"{engine} {mode} {arguments} did not reach its end point: {result.returncode} {result.stdout}")


with tempfile.TemporaryDirectory(prefix="litedb-index-compatibility-") as directory:
    run("Legacy", "create", directory)
    run("Current", "migrate", directory)
    run("Legacy", "refuse", directory)
    run("Current", "verify", directory)

    # The write of the data file at which the first open is killed; -1 is the moment the log is emptied.
    for password in ("", "drain"):
        for stop in (0, 3, -1):
            database = pathlib.Path(directory) / f"drain-{password or 'plain'}-{stop}.db"
            run("Legacy", "drain-seed", database, password, killed=True, build=False)
            run("Current", "drain-stop", database, password, stop, killed=True, build=False)
            run("Legacy", "drain-continue", database, password, killed=True, build=False)
            run("Current", "drain-verify", database, password, build=False)
