import json
import re
import unittest
from pathlib import Path

import select_ci_tier as select
from safety_fixtures import GitRepo

ROOT = Path(__file__).resolve().parents[2]
WORKFLOW = (ROOT / ".github/workflows/_reusable-ci.yml").read_text(encoding="utf-8")
CI = (ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8")
PLAIN = "class Query { }\n"
NATIVE = "class Native { [DllImport(\"c\")] static extern int fsync(int fd); }\n"


def job(name):
    return re.search(rf"^  {re.escape(name)}:\n(.*?)(?=^  \S|\Z)", WORKFLOW, re.M | re.S).group(1)


class SelectTierTests(unittest.TestCase):
    def tier(self, before, after, requested="auto"):
        with GitRepo() as repo:
            base = repo.commit(before)
            repo.commit(after)
            return select.select(requested, base, "HEAD")

    def test_ordinary_code_tests_and_docs_stay_on_linux(self):
        for path in ("LiteDB/Engine/Query.cs", "LiteDB.Tests/Engine/Query_Tests.cs", "docs/query.md",
                     "LiteDB.ReproRunner/Repros/Issue_1/Issue_1.csproj"):
            with self.subTest(path=path):
                self.assertEqual(("linux", {}), self.tier({path: PLAIN}, {path: PLAIN + "// more\n"}))

    def test_platform_code_selects_windows_when_it_appears_stays_or_disappears(self):
        path = "LiteDB/Utils/File.cs"
        for before, after in ((PLAIN, NATIVE), (NATIVE, NATIVE + "// more\n"), (NATIVE, PLAIN), (NATIVE, None), (None, NATIVE)):
            with self.subTest(before=before, after=after):
                tier, found = self.tier({"a.md": "x", path: before}, {path: after})
                self.assertEqual("pr", tier)
                self.assertEqual({path: "contains `DllImport`"}, found)

    def test_build_and_ci_files_select_windows(self):
        for path in ("LiteDB/LiteDB.csproj", "Directory.Build.props", "tests.runsettings", "scripts/run-ci-tests.ps1",
                     ".github/workflows/_reusable-ci.yml", ".github/workflows/ci.yml",
                     ".github/actions/pinned-fixtures/action.yml", "LiteDB/Engine/Reader.NetStd.cs"):
            with self.subTest(path=path):
                self.assertEqual("pr", self.tier({path: "a"}, {path: "b"})[0])

    def test_a_requested_tier_wins_and_an_unknown_one_fails(self):
        for requested in select.TIERS:
            self.assertEqual((requested, {}), self.tier({"LiteDB/A.cs": PLAIN}, {"LiteDB/A.cs": NATIVE}, requested))
        with self.assertRaisesRegex(ValueError, "Unsupported CI tier"):
            self.tier({"a": "a"}, {"a": "b"}, "typo")


class WorkflowTierTests(unittest.TestCase):
    """The jobs a tier starts must be the jobs ci-evidence.json requires in it."""

    def test_job_conditions_match_the_declared_tiers(self):
        jobs = json.loads((ROOT / ".github/safety/ci-evidence.json").read_text(encoding="utf-8"))["jobs"]
        for name, spec in jobs.items():
            body = job(name)
            condition = re.search(r"^    if: (.*)$", body, re.M)
            condition = condition.group(1) if condition else ""
            with self.subTest(job=name):
                if spec["tiers"] == ["full"]:
                    self.assertEqual("inputs.tier == 'full'", condition)
                elif spec["tiers"] == ["pr", "full"]:
                    self.assertTrue("needs.safety-policy.outputs.tier != 'linux'" in condition
                                    or "needs.build-windows.result == 'success'" in condition, condition)
                else:
                    self.assertEqual(["linux", "pr", "full"], spec["tiers"])
                    self.assertNotIn("tier", condition)

    def test_a_failed_selection_runs_the_platform_jobs(self):
        self.assertIn("CI_TIER: ${{ needs.safety-policy.outputs.tier || 'pr' }}", job("safety-evidence"))
        for name in ("build-windows", "test-windows-framework", "test-windows", "released-file-compatibility"):
            with self.subTest(job=name):  # without !cancelled(), a failed policy check would skip the job
                self.assertRegex(job(name), r"(?m)^    if: \$\{\{ !cancelled\(\)")

    def test_only_pull_requests_select_their_tier_automatically(self):
        self.assertIn("github.event_name != 'pull_request' || contains(github.event.pull_request.labels.*.name, 'ci-platforms')) && 'pr'", CI)


if __name__ == "__main__":
    unittest.main()
