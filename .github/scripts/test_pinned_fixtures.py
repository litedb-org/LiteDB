"""Every CI job that reads pinned fixtures gets them from .github/actions/pinned-fixtures, at the commit the readers pin."""
import json
import os
import re
import subprocess
import tempfile
import textwrap
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
ACTION = ROOT / ".github/actions/pinned-fixtures/action.yml"
USES = "uses: ./.github/actions/pinned-fixtures"
TESTS = json.loads((ROOT / "LiteDB.Tests/Resources/artifacts.json").read_text(encoding="utf-8"))
RELEASED = (ROOT / "tools/ReleaseCompatibility/artifacts-revision.txt").read_text(encoding="utf-8").strip()

# Commands that read fixtures, matched after joining the lines of a job. AOT: the suite as a Native AOT binary.
TEST_READERS = re.compile(
    r"run-ci-tests\.ps1|& \$runner |\btest LiteDB(?:\.sln|\.Tests[/ ])|validate-aot-test-suite\.sh"
    r"|test-5021-regression-compatibility\.py|ReproRunner\.Cli(?:\.dll| -c Release --) run ")
RELEASED_READER = re.compile(r"test-release-compatibility\.py")


def jobs():
    """(workflow, job, its text on one line) of every job of every workflow."""
    for path in sorted((ROOT / ".github/workflows").glob("*.yml")):
        body = path.read_text(encoding="utf-8").split("\njobs:\n", 1)[1]
        parts = re.split(r"(?m)^  ([\w-]+):\s*(?:#.*)?$", body)
        for name, text in zip(parts[1::2], parts[2::2]):
            text = re.sub(r"(?m)^\s*#.*$", "", text)
            yield path.name, name, re.sub(r"[\s\\]+", " ", text)


class PinnedFixturesTests(unittest.TestCase):
    def test_every_job_that_reads_fixtures_fetches_them_first(self):
        readers = set()
        for workflow, job, text in jobs():
            for pattern, step in ((TEST_READERS, USES + " -"), (RELEASED_READER, USES + " with: set: released -")):
                reader = pattern.search(text)
                if reader:
                    readers.add(job)
                    with self.subTest(workflow=workflow, job=job, reads=reader.group()):
                        self.assertIn(step, text[:reader.start()], "the job has to run the pinned-fixtures action first")
        # The patterns still find the known readers; a renamed command must not empty this test.
        self.assertLessEqual({"released-file-compatibility", "build-linux", "test-linux", "test-windows", "test-macos",
                              "test-windows-framework", "test-linux-arm64", "repro", "prove"}, readers)

    def test_the_released_databases_are_read_from_the_checkout(self):
        for workflow, job, text in jobs():
            for command in re.findall(r"test-release-compatibility\.py(.{0,80})", text):
                with self.subTest(workflow=workflow, job=job):
                    self.assertTrue(command.startswith(" --artifacts .pinned-fixtures/released/compatibility/released"))

    def test_the_action_takes_the_commit_the_readers_pin(self):
        self.assertEqual(self.pin("tests"), (0, TESTS["revision"], "compatibility/fixtures"))
        self.assertEqual(self.pin("released"), (0, RELEASED, "compatibility/released"))
        self.assertEqual(self.pin("unknown")[0], 1)
        # It is read, not repeated.
        self.assertIsNone(re.search(r"[0-9a-f]{40}", ACTION.read_text(encoding="utf-8")))

    def test_every_pinned_fixture_is_in_the_folder_the_action_fetches(self):
        folder = self.pin("tests")[2]
        for name, entry in TESTS["files"].items():
            with self.subTest(fixture=name):
                self.assertTrue(entry["path"].startswith(folder + "/"))

    @staticmethod
    def pin(fixture_set):
        """(exit code, commit, folder) of the action's own pin step, run in this checkout."""
        script = re.search(r"id: pin\n.*?run: \|\n(.*?)\n\n", ACTION.read_text(encoding="utf-8"), re.S).group(1)
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "output"
            output.touch()
            code = subprocess.run(["bash", "-e", "-o", "pipefail", "-c", textwrap.dedent(script)], cwd=ROOT,
                                  env=dict(os.environ, FIXTURE_SET=fixture_set, GITHUB_OUTPUT=str(output)),
                                  stdout=subprocess.DEVNULL).returncode
            values = dict(line.split("=", 1) for line in output.read_text(encoding="utf-8").splitlines())
        return code, values.get("revision"), values.get("folder")


if __name__ == "__main__":
    unittest.main()
