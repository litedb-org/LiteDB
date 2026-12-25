"""Select the coverage tier of a pull request (docs/rules/safety-evidence.md#ci-tiers).

The tier "auto" becomes "linux", or "pr" (Linux, Windows and .NET Framework) when the
change touches platform-specific code. A product file counts as platform-specific by
what it contains, before or after the change, so a new P/Invoke needs no list update.
Any other tier is passed through. The selection decides only when the platform jobs
run: a pull request needs the pr tier before it is merged in any case.
"""
import argparse
import os
import re
import sys

import safety_common as common

TIERS = ("linux", "pr", "full")
# Build, runtime and CI files that change what the platform jobs run.
PATHS = re.compile(
    r"^(LiteDB/LiteDB\.csproj|LiteDB\.Tests/LiteDB\.Tests\.csproj|LiteDB\.Tests\.SharedMutexHarness/.*\.csproj"
    r"|Directory\.[^/]*|global\.json|tests\.runsettings|scripts/(run-ci-tests|download-retry)\.ps1"
    r"|\.github/workflows/(_reusable-)?ci\.yml|\.github/actions/.*|\.github/safety/ci-evidence\.json"
    r"|\.github/scripts/(test-crossuser-windows\.ps1|select_ci_tier\.py)|LiteDB/.*\.NetStd\.cs)$")
PRODUCT = re.compile(r"^LiteDB/.*\.cs$")
CONTENT = re.compile(
    r"\b(OperatingSystem|RuntimeInformation|OSPlatform|OSVersion|DllImport|LibraryImport|NETFRAMEWORK|NETSTANDARD\w*"
    r"|NET4\d+|MemoryMappedFile|FileShare)\b|\bnew Mutex\b|\bFile\.(Move|Replace)\b")


def reasons(paths, trees):
    """Return {path: why} for every changed path that needs the platform jobs."""
    found = {}
    for path in sorted(paths):
        if PATHS.match(path):
            found[path] = "build, runtime or CI file"
        elif PRODUCT.match(path):
            matches = (CONTENT.search(tree.read(path) or "") for tree in trees)
            match = next(filter(None, matches), None)
            if match:
                found[path] = f"contains `{match.group(0)}`"
    return found


def select(tier, base, head):
    """Return (tier, reasons); the reasons are empty unless the change itself selected the tier."""
    if tier in TIERS:
        return tier, {}
    if tier != "auto":
        raise ValueError(f"Unsupported CI tier: {tier}")
    found = reasons(common.changed_files(base, head), [common.Tree(head), common.Tree(base)])
    return ("pr" if found else "linux"), found


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--tier", required=True, help="auto, linux, pr or full")
    parser.add_argument("--base", required=True)
    parser.add_argument("--head", default="HEAD")
    args = parser.parse_args(argv)
    tier, found = select(args.tier, args.base, args.head)
    lines = [f"## CI tier: {tier}", ""]
    if found:
        lines += ["The change touches platform-specific code:", ""] + [f"- `{path}`: {why}" for path, why in found.items()]
    elif args.tier == "auto":
        lines.append("No platform-specific code changed. Add the label `ci-platforms` before merging.")
    else:
        lines.append("Requested by the event or a label.")
    print("\n".join(lines))
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as summary:
            summary.write("\n".join(lines) + "\n")
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
            output.write(f"tier={tier}\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
