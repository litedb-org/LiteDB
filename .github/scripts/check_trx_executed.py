"""Fail unless a TRX file exists, finished, and executed at least one test with none failed or skipped.

Used by the checkpoint-modes CI job so that a session whose filter stops matching cannot pass silently
(docs/checkpoint-modes.md, docs/rules/safety-evidence.md)."""
import sys
import xml.etree.ElementTree as ElementTree

NAMESPACE = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"


def check(path):
    try:
        root = ElementTree.parse(path).getroot()
    except (OSError, ElementTree.ParseError) as error:
        return f"no readable TRX at {path}: {error}"
    summary = root.find(f"{NAMESPACE}ResultSummary")
    counters = None if summary is None else summary.find(f"{NAMESPACE}Counters")
    if counters is None:
        return f"{path} has no result counters"
    # A run stopped by the session timeout ("Test Run Aborted") still counts the tests it passed.
    if summary.get("outcome") != "Completed":
        return f"{path} did not complete (outcome {summary.get('outcome')!r})"
    values = {name: int(counters.get(name, "0"))
              for name in ("total", "executed", "passed", "failed", "aborted", "timeout", "notExecuted")}
    if values["total"] == 0 or values["executed"] == 0:
        return f"{path} executed no tests ({values})"
    if (values["failed"] or values["aborted"] or values["timeout"] or values["notExecuted"]
            or values["passed"] != values["executed"] or values["executed"] != values["total"]):
        return f"{path} did not pass every selected test ({values})"
    return None


def main(argv):
    path, label = argv[1], argv[2] if len(argv) > 2 else argv[1]
    problem = check(path)
    if problem:
        print(f"::error title=Checkpoint Syncs=2 session::{label}: {problem}")
        return 1
    print(f"{label}: TRX executed tests and all passed")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
