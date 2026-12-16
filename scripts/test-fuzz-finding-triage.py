#!/usr/bin/env python3
"""Regression tests for fuzz finding normalization and registry policy."""

import importlib.util
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path


SCRIPT = Path(__file__).with_name("summarize-fuzz-artifacts.py")
sys.dont_write_bytecode = True
SPEC = importlib.util.spec_from_file_location("fuzz_triage", SCRIPT)
TRIAGE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(TRIAGE)


class FuzzFindingTriageTests(unittest.TestCase):
    def test_open_and_closed_known_findings_stay_canonical(self):
        self.assertEqual("record", TRIAGE.triage_action("known", "open"))
        self.assertEqual("record", TRIAGE.triage_action("known", "closed"))

    def test_expected_fixed_and_unknown_have_distinct_actions(self):
        self.assertEqual("suppress", TRIAGE.triage_action("expected", "open"))
        self.assertEqual("regression", TRIAGE.triage_action("fixed", "closed"))
        self.assertEqual("file", TRIAGE.triage_action("unknown", None))

    def test_fingerprint_removes_volatile_values_but_keeps_defect_identity(self):
        first = ("orphan seed=17 step 44 page 0006:21 doc_id=81 count=3 "
                 "request_id=110ec58a-a0f2-4ac4-8393-c866d813b8d1 value_0x1234")
        second = ("orphan seed=99 step 101 page 0004:08 doc_id=92 count=7 "
                  "request_id=220ec58a-a0f2-4ac4-8393-c866d813b8d2 value_0xabcd")
        different = "backlink seed=17 step 44 page 0006:21 doc_id=81 count=3"

        self.assertEqual(TRIAGE.normalize_fingerprint(first), TRIAGE.normalize_fingerprint(second))
        self.assertNotEqual(TRIAGE.normalize_fingerprint(first), TRIAGE.normalize_fingerprint(different))

    def test_summary_classifies_registry_states_and_unknown(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            registry_path = root / "registry.json"
            registry_path.write_text(json.dumps({
                "schemaVersion": 1,
                "findings": [
                    {"target": "vector", "fingerprint": "ORPHAN_PAGE_0006:21", "issue": 1, "status": "known"},
                    {"target": "rebuild", "fingerprint": "CHECKSUM_COUNT=7", "issue": 2, "status": "expected"},
                    {"target": "api", "fingerprint": "HANG_API", "issue": 3, "status": "fixed"},
                ],
            }), encoding="utf-8")
            self._write_run(root, "known", "vector", "ORPHAN_PAGE_0004:08", 11)
            self._write_run(root, "expected", "rebuild", "CHECKSUM_COUNT=99", 12)
            self._write_run(root, "fixed", "api", "HANG_API", 13)
            self._write_run(root, "unknown", "value", "NEW_DEFECT", 14)

            document = TRIAGE.summarize(root, TRIAGE.load_registry(registry_path))

        by_target = {item["target"]: item for item in document["failures"]}
        self.assertEqual("known", by_target["vector"]["status"])
        self.assertEqual("expected", by_target["rebuild"]["status"])
        self.assertEqual("fixed", by_target["api"]["status"])
        self.assertEqual("unknown", by_target["value"]["status"])
        self.assertEqual(2, document["blockingFailures"])

    def test_dropped_corpus_cases_reach_the_run_summary(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / "interesting-corpus-dropped.jsonl").write_text("\n".join(json.dumps(entry) for entry in [
                {"Target": "index", "Seed": 1, "Count": 3, "InputFile": "interesting-inputs/a.bin",
                 "reason": "input file missing"},
                {"Target": "index", "Seed": 2, "Count": 4, "InputFile": "interesting-inputs/b.bin",
                 "reason": "input file missing"},
                {"Target": "query", "Seed": 3, "Count": 5, "InputFile": "interesting-inputs/c.bin",
                 "reason": "input file missing"},
            ]) + "\n", encoding="utf-8")
            summary = root / "summary.md"
            document = TRIAGE.summarize(root, {})
            previous = os.environ.get("GITHUB_STEP_SUMMARY")
            os.environ["GITHUB_STEP_SUMMARY"] = str(summary)
            try:
                TRIAGE.write_github_summary(document)
            finally:
                if previous is None:
                    del os.environ["GITHUB_STEP_SUMMARY"]
                else:
                    os.environ["GITHUB_STEP_SUMMARY"] = previous
            text = summary.read_text(encoding="utf-8")

        self.assertEqual({"count": 3, "reasons": {"input file missing": 3}, "targets": {"index": 2, "query": 1}},
                         document["droppedCorpusCases"])
        self.assertEqual(0, document["blockingFailures"])
        self.assertIn("dropped 3 retained interesting case(s): input file missing (3)", text)
        self.assertIn("index (2), query (1)", text)

    def test_no_dropped_corpus_cases_add_no_summary_line(self):
        with tempfile.TemporaryDirectory() as temporary:
            document = TRIAGE.summarize(Path(temporary), {})
        self.assertEqual(0, document["droppedCorpusCases"]["count"])
        self.assertEqual(0, document["repinnedCorpusCases"]["count"])

    def test_repinned_corpus_cases_reach_the_run_summary(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / "interesting-corpus-repinned.jsonl").write_text("\n".join(json.dumps(entry) for entry in [
                {"Target": "wal", "Seed": 1, "Count": 3, "previousTraceHash": "A", "traceHash": "B",
                 "contract": "change-1"},
                {"Target": "power-loss", "Seed": 2, "Count": 4, "previousTraceHash": "C", "traceHash": "D",
                 "contract": "change-1"},
            ]) + "\n", encoding="utf-8")
            summary = root / "summary.md"
            document = TRIAGE.summarize(root, {})
            previous = os.environ.get("GITHUB_STEP_SUMMARY")
            os.environ["GITHUB_STEP_SUMMARY"] = str(summary)
            try:
                TRIAGE.write_github_summary(document)
            finally:
                if previous is None:
                    del os.environ["GITHUB_STEP_SUMMARY"]
                else:
                    os.environ["GITHUB_STEP_SUMMARY"] = previous
            text = summary.read_text(encoding="utf-8")

        self.assertEqual({"count": 2, "contracts": {"change-1": 2}, "targets": {"power-loss": 1, "wal": 1}},
                         document["repinnedCorpusCases"])
        self.assertEqual(0, document["blockingFailures"])
        self.assertIn("re-pinned 2 retained interesting case(s) after generation-contract change(s) change-1 (2)", text)
        self.assertIn("power-loss (1), wal (1)", text)

    @staticmethod
    def _write_run(root: Path, name: str, target: str, failure_id: str, seed: int) -> None:
        directory = root / name
        directory.mkdir()
        (directory / "run.json").write_text(json.dumps({
            "status": "failed", "target": target, "failureId": failure_id, "seed": seed,
        }), encoding="utf-8")


if __name__ == "__main__":
    unittest.main()
