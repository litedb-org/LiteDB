"""The release workflows refuse a run that would publish another version than the tagged one."""
import os
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
WORKFLOWS = ROOT / ".github/workflows"


@unittest.skipIf(os.name == "nt", "the release workflows run on Linux")
class ReleaseVersionTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.repository = Path(temporary.name)
        self.git("init", "-q")
        self.commit("v5.0.21", "v5.0.22")
        self.commit("v6.0.0-prerelease.0001", "v6.0.0-prerelease.9.10")
        self.commit()

    def git(self, *arguments):
        subprocess.run(["git", "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false",
                        *arguments], cwd=self.repository, check=True, capture_output=True)

    def commit(self, *tags):
        self.git("commit", "-q", "--allow-empty", "-m", "change")
        for tag in tags:
            self.git("tag", "--no-sign", tag)

    def script(self, name, *arguments, ref="refs/heads/master"):
        result = subprocess.run(["bash", str(ROOT / "scripts" / name), *arguments], cwd=self.repository,
                                env={**os.environ, "GITHUB_REF": ref}, capture_output=True, text=True)
        return result.returncode, result.stdout.strip(), result.stderr

    def check(self, publishing, release_ref="master", ref="refs/heads/master"):
        return self.script("check-release-ref.sh", release_ref, publishing, ref=ref)

    def test_the_first_release_of_a_major_version_can_be_tagged(self):
        self.assertEqual((0, "6.0.0", ""), self.script("next-release-version.sh", "major"))

    def test_a_version_older_than_the_prereleases_of_the_code_is_refused(self):
        for bump in ("patch", "minor"):
            code, output, error = self.script("next-release-version.sh", bump)
            self.assertEqual((1, ""), (code, output))
            self.assertIn("prereleases of 6.0.0", error)

    def test_later_versions_count_from_the_newest_stable_tag(self):
        self.commit("v6.0.0", "v6.0.9")
        self.commit("v6.0.10")
        self.commit()
        for bump, version in (("patch", "6.0.11"), ("minor", "6.1.0"), ("major", "7.0.0")):
            self.assertEqual((0, version, ""), self.script("next-release-version.sh", bump))

    def test_a_tag_that_the_commit_does_not_contain_is_ignored(self):
        self.git("checkout", "-q", "-b", "other")
        self.commit("v6.0.0")
        self.git("checkout", "-q", "-")
        self.assertEqual((0, "6.0.0", ""), self.script("next-release-version.sh", "major"))

    def test_publishing_needs_a_stable_tag_on_the_commit_itself(self):
        self.commit("v6.0.0")
        self.commit("v6.0.1-rc.1")
        code, output, error = self.check("true")
        self.assertEqual((1, ""), (code, output))
        self.assertIn("no version tag", error)
        code, output, _ = self.check("false")
        self.assertEqual((0, ""), (code, output))

    def test_a_tagged_commit_gives_its_version(self):
        self.commit("v6.0.0")
        self.assertEqual((0, "6.0.0", ""), self.check("true"))
        self.assertEqual((0, "6.0.0", ""), self.check("true", "v6.0.0", "refs/tags/v6.0.0"))

    def test_two_stable_tags_on_one_commit_are_refused(self):
        self.commit("v6.0.0", "v6.0.1")
        self.assertIn("more than one", self.check("false")[2])

    def test_a_run_started_from_another_ref_is_refused_even_as_a_dry_run(self):
        self.commit("v6.0.0")
        for release_ref in ("master", "v6.0.0"):
            code, output, error = self.check("false", release_ref, "refs/heads/dev")
            self.assertEqual((1, ""), (code, output))
            self.assertIn("started from refs/heads/dev", error)

    def test_the_workflows_use_the_checks_before_anything_is_tested_tagged_or_published(self):
        release = (WORKFLOWS / "publish-release.yml").read_text(encoding="utf-8")
        self.assertLess(release.index("check-release-ref.sh"), release.index("\n  test:\n"))
        self.assertLess(release.index("- name: Require the tagged version"), release.index("dotnet pack"))
        tag = (WORKFLOWS / "tag-version.yml").read_text(encoding="utf-8")
        self.assertLess(tag.index("next-release-version.sh"), tag.index("git tag -a"))


if __name__ == "__main__":
    unittest.main()
