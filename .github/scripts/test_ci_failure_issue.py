import unittest
from unittest.mock import patch

import ci_failure_issue as issue

GOOD, BAD, NEWER = "a" * 40, "b" * 40, "c" * 40
ENV = {"GITHUB_SHA": BAD, "GITHUB_RUN_ID": "7", "GITHUB_REF_NAME": "dev", "GITHUB_WORKFLOW": "Full CI"}


class FakeGitHub:
    def __init__(self, issues=(), good=(GOOD,), broken=()):
        self.issues, self.good, self.broken, self.posted = list(issues), good, broken, []

    def __call__(self, path, **fields):
        if any(part in path for part in self.broken):
            raise RuntimeError(f"gh api {path} failed: HTTP 502")
        if fields:
            self.posted.append((path, fields))
            return {"html_url": "url"}
        if "/jobs" in path:
            return {"jobs": [{"name": "Test (Windows)", "conclusion": "failure", "html_url": "job"},
                             {"name": "Test (macOS)", "conclusion": "cancelled", "html_url": "slow"},
                             {"name": "Test (Linux)", "conclusion": "success", "html_url": "fine"}]}
        if "/runs?" in path:
            return {"workflow_runs": [{"head_sha": sha, "html_url": "run-" + sha[0]} for sha in self.good]}
        if "/compare/" in path:
            messages = ["First (#12)\n\nbody", "Thanks @someone `code` (see #5)", "Merge pull request #34 from a/b"]
            status = {GOOD: "ahead", BAD: "identical", NEWER: "behind"}[path.rsplit("/", 1)[1].split("...")[0]]
            return {"status": status, "total_commits": 3, "commits": [{"sha": str(i) * 40, "commit": {"message": m}} for i, m in enumerate(messages)]}
        if "/issues?" in path:
            page = int(path.rsplit("page=", 1)[1])
            return self.issues[(page - 1) * 100:page * 100]
        raise AssertionError(path)


class FailureIssueTests(unittest.TestCase):
    def report(self, **options):
        with patch.object(issue, "gh", FakeGitHub(**options)):
            return issue.report("o/r", "full-ci.yml", ENV)

    def test_the_report_names_the_failed_jobs_the_commits_and_their_pull_requests(self):
        body = self.report()
        self.assertIn("[This run](https://github.com/o/r/actions/runs/7) of `Full CI` failed", body)
        self.assertIn("[`Test (Windows)`](job)\n", body)
        self.assertIn("[`Test (macOS)`](slow) (timed out or cancelled)", body)
        self.assertNotIn("Test (Linux)", body)
        self.assertIn("`First (#12)` #12", body)
        self.assertIn("`Merge pull request #34 from a/b` #34", body)
        self.assertIn("`Thanks @someone 'code' (see #5)`\n", body)  # as code: it mentions nobody

    def test_the_same_commit_passing_before_points_at_an_unstable_test(self):
        self.assertIn("the same commit passed before", self.report(good=(BAD,)))
        self.assertIn("No earlier run of this workflow has passed.", self.report(good=()))

    def test_a_newer_commit_that_passed_first_is_not_the_baseline(self):
        self.assertIn("3 commits since the last run that passed ([aaaaaaaaa](run-a))", self.report(good=(NEWER, GOOD)))
        self.assertIn("None of the latest passing runs", self.report(good=(NEWER,)))

    def test_a_failed_lookup_still_reports_the_run(self):
        body = self.report(broken=("/jobs", "/compare/"))
        self.assertIn("actions/runs/7", body)
        self.assertEqual(2, body.count("The lookup failed"))

    def test_a_long_list_is_cut_with_its_count(self):
        self.assertEqual(["x"] * issue.SHOWN + ["- and 2 more commits"], issue.capped(["x"] * (issue.SHOWN + 2), "commits"))

    def test_the_first_failure_opens_the_issue_and_later_ones_comment(self):
        github = FakeGitHub(issues=[{"title": "other", "number": 1}] * 100 + [{"title": "T", "number": 2, "pull_request": {}}])
        with patch.object(issue, "gh", github):
            issue.publish("o/r", "T", "body")
            github.issues.append({"title": "T", "number": 3})
            issue.publish("o/r", "T", "again")
        self.assertEqual("repos/o/r/issues", github.posted[0][0])
        self.assertEqual(("repos/o/r/issues/3/comments", {"body": "again"}), github.posted[1])


if __name__ == "__main__":
    unittest.main()
