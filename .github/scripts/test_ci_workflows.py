"""What runs where (docs/rules/safety-evidence.md#ci-tiers), checked on the workflow files as text."""
import json
import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
WORKFLOWS = {path.name: path.read_text(encoding="utf-8") for path in (ROOT / ".github/workflows").glob("*.yml")}
LABELS = "github.event.pull_request.labels.*.name"
LABELLED = f"contains({LABELS}, 'full-ci') || contains({LABELS}, 'ci-platforms')"
DRAFT_GUARD = f"github.event.pull_request.draft != true || {LABELLED}"


def jobs(name):
    """{job: its text} of a workflow."""
    text = WORKFLOWS[name].split("\njobs:\n", 1)[1]
    return dict(re.findall(r"^  ([\w-]+):\n(.*?)(?=^  [\w-]+:\n|\Z)", text, re.M | re.S))


def condition(job):
    match = re.search(r"^    if: (?:>-\n((?:      .*\n)+)|(.*)\n)", job, re.M)
    return " ".join((match.group(1) or match.group(2)).split()) if match else ""


class DraftTests(unittest.TestCase):
    """A draft starts no job until it is ready for review or has a CI label."""

    def pull_request_workflows(self):
        found = [name for name, text in WORKFLOWS.items() if re.search(r"^  pull_request:", text, re.M)]
        self.assertIn("ci.yml", found)
        return found

    def test_marking_a_pull_request_ready_starts_every_workflow(self):
        for name in self.pull_request_workflows():
            with self.subTest(workflow=name):
                types = re.search(r"^  pull_request:\n    types: \[(.*)\]", WORKFLOWS[name], re.M)
                self.assertIsNotNone(types, "declare the types: the default ones lack ready_for_review")
                self.assertLessEqual({"opened", "synchronize", "reopened", "ready_for_review"},
                                     set(types.group(1).split(", ")))

    def test_every_job_that_a_draft_could_start_has_the_guard(self):
        other_events = re.compile(r"github\.event_name == '(schedule|workflow_dispatch|push)'")
        for name in self.pull_request_workflows():
            for job, body in jobs(name).items():
                rule = condition(body)
                with self.subTest(workflow=name, job=job):
                    if re.search(r"^    needs:", body, re.M) and not re.search(r"always\(\)|cancelled\(\)", rule):
                        continue  # skipped together with the job it needs
                    self.assertTrue(DRAFT_GUARD in rule or LABELLED in rule or f"contains({LABELS}, 'full-ci')" in rule
                                    or ".result != 'skipped'" in rule or other_events.search(rule)
                                    or "inputs.suite == " in rule
                                    or f"contains({LABELS}, 'benchmark')" in rule, rule)  # asked for by name


class TierTests(unittest.TestCase):
    def test_job_conditions_match_the_declared_tiers(self):
        declared = json.loads((ROOT / ".github/safety/ci-evidence.json").read_text(encoding="utf-8"))["jobs"]
        rules = {("full",): "inputs.tier == 'full'", ("platforms", "full"): "inputs.tier != 'linux'",
                 ("linux", "platforms", "full"): ""}
        for name, spec in declared.items():
            with self.subTest(job=name):
                self.assertEqual(rules[tuple(spec["tiers"])], condition(jobs("_reusable-ci.yml")[name]))

    def test_a_pull_request_tests_linux_unless_a_label_asks_for_more(self):
        build = " ".join(jobs("ci.yml")["build-and-test"].split())
        self.assertIn(f"inputs.tier || contains({LABELS}, 'full-ci') && 'full' "
                      f"|| contains({LABELS}, 'ci-platforms') && 'platforms' || 'linux'", build)

    def test_a_prerelease_needs_green_windows_and_macos_tests_of_its_commit(self):
        publish = jobs("publish-prerelease.yml")
        self.assertIn("needs: [ci-checks, index-migration, transaction-handles]", publish["publish"])
        self.assertEqual("", condition(publish["publish"]))  # the default: every needed job succeeded
        self.assertIn("tier: platforms", publish["ci-checks"])

    def test_the_nightly_run_covers_everything_and_starts_by_hand_too(self):
        self.assertRegex(WORKFLOWS["full-ci.yml"], r"(?s)schedule:.*\n  workflow_dispatch:")
        nightly = jobs("full-ci.yml")
        self.assertIn("tier: full", nightly["ci-checks"])
        self.assertIn("tier: full", nightly["reprorunner"])
        self.assertIn("index-migration", nightly)

    def test_a_failure_on_dev_is_reported_whichever_job_failed(self):
        for name in ("full-ci.yml", "publish-prerelease.yml", "fuzz.yml"):
            with self.subTest(workflow=name):
                found = jobs(name)
                report = found["notify-ci-failure"]
                needs = set(re.search(r"^    needs: \[(.*)\]", report, re.M).group(1).split(", "))
                by_hand = {job for job, body in found.items() if re.search(r"inputs\.(?!macos_qualification \}\})", condition(body))
                           and not re.search(r"schedule|push|!= 'workflow_dispatch'|!inputs", condition(body))}
                self.assertEqual(set(found) - {"notify-ci-failure"} - by_hand, needs)
                self.assertIn(f"--workflow {name}", report)


if __name__ == "__main__":
    unittest.main()
