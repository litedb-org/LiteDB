"""Fast synthetic checks of the S0 audit; does not execute a benchmark."""
import copy
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

HERE = Path(__file__).resolve().parent
SCRIPT = HERE / "summarize.py"
sys.path.insert(0, str(HERE.parents[2] / "tools" / "SharedRequestBenchmarks"))
import run  # noqa: E402

CANDIDATE = "14fa667b323516f9cfa7cbaf6c063d64f2f02f29"
HARNESS = "0" * 40
LEGS = {"Linux": ("Ubuntu 24.04.3 LTS", "X64"), "Windows": ("Microsoft Windows 10.0.26100", "X64"),
        "Darwin": ("Darwin 24.6.0 Darwin Kernel", "Arm64")}
LATENCY = {"v5": 1.0, "pair-v5": 1.0, "linger0": 3.0, "linger": 2.0, "anchor": 0.5}


def process(os_text, arch, config):
    return dict(os=os_text, architecture=arch, framework=".NETCoreApp,Version=v8.0", runtime=".NET 8.0.22",
                candidateCommit=CANDIDATE, harnessCommit=HARNESS, tieredCompilation="0", smoke=False,
                assemblySha256="v5" if config in ("v5", "pair-v5") else "v6", milliseconds=10,
                start="2026-12-11T00:00:00Z", end="2026-12-11T00:00:01Z", idleAfterLoop=[config == "linger"])


def leg_rows(os_text, arch):
    rows = []
    for repetition in (1, 2):
        for round_id in range(6):
            for group in run.groups():
                for c in group:
                    value = 0.01 if c["kind"] == "probe" else LATENCY.get(c["config"], 4.0)
                    rows.append(dict(c, repetition=repetition, round=round_id, smoke=False, failed=False, verified=True,
                                     latencyMs=value, medianMs=value, p99Ms=value, peakOverlappingWorkers=c["processCount"],
                                     processes=[process(os_text, arch, c["config"]) for _ in range(c["processCount"])]))
    return rows


class SummaryAuditTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.root = Path(self.directory.name)
        self.files = {}
        for name, (os_text, arch) in LEGS.items():
            path = self.root / "artifacts" / name / "all.json"
            path.parent.mkdir(parents=True)
            path.write_text(json.dumps(leg_rows(os_text, arch)))
            self.files[name] = path

    def tearDown(self):
        self.directory.cleanup()

    def summarize(self):
        return subprocess.run([sys.executable, str(SCRIPT), str(self.root / "artifacts"), str(self.root / "report"),
                               CANDIDATE, HARNESS], capture_output=True, text=True)

    def test_accepts_complete_evidence_and_computes_paired_ratios(self):
        result = self.summarize()
        self.assertEqual(result.returncode, 0, result.stderr)
        summary = json.loads((self.root / "report" / "summary.json").read_text())
        self.assertEqual(set(summary), {"Linux x64", "Windows x64", "macOS ARM64"})
        q = summary["Windows x64"]["questions"]
        self.assertAlmostEqual(q["A linger/v5 read"]["median"], 2.0)
        self.assertAlmostEqual(q["B linger/linger0 insert"]["median"], 2 / 3)
        self.assertAlmostEqual(q["C (anchor+2*probe-plain)/v5 read"]["median"], 0.52)
        self.assertEqual(q["A linger/v5 read"]["n"], 12)

    def test_failed_sample_is_excluded_and_counted_not_rejected(self):
        rows = json.loads(self.files["Darwin"].read_text())
        victim = next(r for r in rows if r["kind"] == "four" and r["config"] == "linger")
        victim.update(failed=True, verified=False, error="IOException native35", processes=[])
        self.files["Darwin"].write_text(json.dumps(rows))
        result = self.summarize()
        self.assertEqual(result.returncode, 0, result.stderr)
        summary = json.loads((self.root / "report" / "summary.json").read_text())
        self.assertEqual(len(summary["macOS ARM64"]["excluded"]), 1)
        self.assertEqual(summary["macOS ARM64"]["questions"][f"K four linger/v5 {victim['scenario']}"]["n"], 11)

    def test_rejects_incomplete_or_wrong_identity(self):
        original = json.loads(self.files["Linux"].read_text())
        mutations = [lambda r: r.pop(),
                     lambda r: r.append(copy.deepcopy(r[0])),
                     lambda r: r[0]["processes"][0].update(candidateCommit="wrong"),
                     lambda r: r[0]["processes"][0].update(harnessCommit="wrong"),
                     lambda r: r[0].update(verified=False),
                     lambda r: r[0].update(smoke=True),
                     lambda r: r[0]["processes"][0].update(tieredCompilation=None),
                     lambda r: next(x for x in r if x["config"] == "linger")["processes"][0].update(assemblySha256="other")]
        for mutate in mutations:
            rows = copy.deepcopy(original)
            mutate(rows)
            self.files["Linux"].write_text(json.dumps(rows))
            self.assertNotEqual(self.summarize().returncode, 0)
        self.files["Linux"].write_text(json.dumps(original))
        duplicate = self.root / "artifacts" / "again" / "all.json"
        duplicate.parent.mkdir()
        duplicate.write_text(json.dumps(original))
        self.assertNotEqual(self.summarize().returncode, 0)


if __name__ == "__main__":
    unittest.main()
