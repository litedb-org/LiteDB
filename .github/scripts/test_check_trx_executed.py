import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(__file__))
import check_trx_executed  # noqa: E402

TEMPLATE = """<?xml version="1.0" encoding="utf-8"?>
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <ResultSummary outcome="{outcome}">
    <Counters total="{total}" executed="{executed}" passed="{passed}" failed="{failed}" error="0" timeout="0"
      aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0"
      warning="0" completed="0" inProgress="0" pending="0" />
  </ResultSummary>
</TestRun>"""


class CheckTrxExecutedTests(unittest.TestCase):
    def check(self, text):
        with tempfile.NamedTemporaryFile("w", suffix=".trx", delete=False) as handle:
            handle.write(text)
        try:
            return check_trx_executed.check(handle.name)
        finally:
            os.unlink(handle.name)

    def trx(self, outcome="Completed", total=3, executed=3, passed=3, failed=0):
        return TEMPLATE.format(outcome=outcome, total=total, executed=executed, passed=passed, failed=failed)

    def test_completed_session_with_passing_tests_passes(self):
        self.assertIsNone(self.check(self.trx()))

    def test_a_filter_that_matches_nothing_fails(self):
        self.assertIn("executed no tests", self.check(self.trx(total=0, executed=0, passed=0)))

    def test_a_session_stopped_by_its_timeout_fails(self):
        self.assertIn("did not complete", self.check(self.trx(outcome="Aborted", total=900, executed=902, passed=902)))

    def test_a_failed_test_fails(self):
        self.assertIsNotNone(self.check(self.trx(outcome="Failed", passed=2, failed=1)))
        self.assertIn("did not pass", self.check(self.trx(passed=2, failed=1)))

    def test_missing_or_unreadable_results_fail(self):
        self.assertIn("no readable TRX", check_trx_executed.check(os.path.join(tempfile.gettempdir(), "missing.trx")))
        self.assertIn("no readable TRX", self.check("not xml"))


if __name__ == "__main__":
    unittest.main()
