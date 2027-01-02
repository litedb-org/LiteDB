"""Synthetic timings only: these tests never run a workload or benchmark."""
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

SPEED = Path(__file__).resolve().parents[2] / "tools/Ab5021Benchmarks/Speed"


def module(name):
    spec = importlib.util.spec_from_file_location("speed_" + name, SPEED / f"{name}.py")
    loaded = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(loaded)
    return loaded


REPORT = module("report")
RUNNER = module("run")


class SpeedReportTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.directory = Path(temp.name)
        (self.directory / "raw").mkdir()

    def write(self, round_number, library, milliseconds, api="doc"):
        windows = [dict(milliseconds=m, jittedMethods=20, jitMilliseconds=1.0, allocatedBytes=1000) for m in milliseconds]
        (self.directory / "raw" / f"r{round_number:02}-{library}-{api}.json").write_text(json.dumps(
            dict(identity=dict(runtime=".NET 10"), scenarios=[dict(scenario="find", ops=10, docsPerOp=1, windows=windows)])))

    def test_a_round_is_the_median_window_per_operation(self):
        self.write(1, "v5", [1.0, 9.0, 2.0])
        self.write(2, "v5", [3.0, 3.0, 3.0])
        rows = REPORT.load(self.directory, 2)
        self.assertEqual([200.0, 300.0], rows[("v5", "doc")]["find"]["rounds"])

    def test_a_missing_round_or_an_empty_window_is_an_error(self):
        self.write(1, "v5", [1.0])
        with self.assertRaisesRegex(ValueError, "Expected rounds"):
            REPORT.load(self.directory, 2)
        self.write(2, "v5", [0.0])
        with self.assertRaisesRegex(ValueError, "No valid windows"):
            REPORT.load(self.directory, 2)

    def test_noise_marks(self):
        self.assertEqual(REPORT.SEPARATE, REPORT.compare([1.0, 1.1], [1.2, 1.3])["mark"])
        self.assertEqual(REPORT.SEPARATE, REPORT.compare([1.2, 1.3], [1.0, 1.1])["mark"])
        # Drift moves both libraries: the ranges overlap, every pair agrees.
        self.assertEqual(REPORT.CONSISTENT, REPORT.compare([1.0, 2.0], [1.1, 2.1])["mark"])
        self.assertEqual(REPORT.NOISE, REPORT.compare([1.0, 2.0], [1.1, 1.9])["mark"])
        cell = REPORT.compare([1.0, 3.0], [2.0, 2.0])
        self.assertEqual((1.0, 0.5, 1.5), (cell["ratio"], cell["low"], cell["high"]))

    def test_the_report_names_all_libraries(self):
        for number in (1, 2):
            for library, value in (("v5", 4.0), ("before", 2.0), ("after", 1.0)):
                self.write(number, library, [value])
        rows = REPORT.load(self.directory, 2)
        text = REPORT.write(self.directory, dict(set="small", rounds=2, image="ubuntu24", commits={}), rows)
        self.assertIn("| find | 10 | 1 | 400 (0%) | 200 (0%) | 100 (0%) | 0.50 [0.50-0.50] | 0.25 [0.25-0.25] |", text)
        self.assertIn("after / 5.0.21", (self.directory / "report.csv").read_text())

    def test_every_library_runs_once_per_round_and_in_every_position(self):
        libraries = ["v5", "before", "after"]
        firsts = set()
        for number in range(1, 4):
            order = RUNNER.process_order(number, "small", libraries)
            self.assertEqual(8, len(set(order)))
            self.assertNotIn(("v5", "generated"), order)
            firsts.add([library for library, api in order if api == "doc"][0])
        self.assertEqual(set(libraries), firsts)
        self.assertEqual([("after", "mapped"), ("v5", "mapped"), ("before", "mapped")], RUNNER.process_order(3, "lookup", libraries))
        self.assertEqual({("v5", "mapped"), ("before", "mapped"), ("after", "mapped"), ("before", "one_sync"), ("after", "one_sync"),
                          ("before", "one_sync_lazy"), ("after", "one_sync_lazy")}, set(RUNNER.process_order(1, "commit", libraries)))
        self.assertEqual(("commit", "commit"), (RUNNER.base_set("commit_memory"), RUNNER.base_set("commit")))

    def write_cell(self, name, succeeded, failures=None, violations=()):
        (self.directory / "raw" / f"{name}.json").write_text(json.dumps(dict(identity=dict(runtime=".NET 10"), result=dict(
            succeeded=succeeded, opsPerSecond=succeeded / 5, failures=failures or {}, violations=list(violations), seconds=5.1, medianUs=10.0, p99Us=20.0, maxUs=30.0,
            cpuSeconds=5.1, lockContentions=51, callersWithoutSuccess=0, maxThreads=9, maxPoolThreads=4))))
        return dict(process=name, exitCode=0, seconds=6.0)

    def environment(self, order):
        return dict(set="reads", rounds=1, image="ubuntu24", commits={}, cpuCount=4, order=order,
                    diskFlush=[dict(medianUs=200.0, p99Us=900.0)])

    def test_throughput_reports_rates_and_failed_operations(self):
        order = [self.write_cell("r01-v5-find_with_log-256-pool", 1000),
                 self.write_cell("r01-after-find_with_log-256-pool", 2000, {"LiteException: refused | lock": 7})]
        text, problems = REPORT.write_throughput(self.directory, self.environment(order))
        self.assertEqual([], problems)
        self.assertIn("| 256 | pool | 200 (0%) | 10.0 | 20.0 | 9 | 400 (0%) | 10.0 | 20.0 | 9 | 2.00 [2.00-2.00] |", text)
        self.assertIn("| find_with_log | 256 | pool | after | 2,000 | 7 | 0 | 7 x LiteException: refused / lock |", text)
        self.assertIn("median 200, p99 900", text)

    def test_throughput_names_missing_and_wrong_results(self):
        order = [self.write_cell("r01-after-find_with_log-1-pool", 10, violations=["a find returned a wrong document"]),
                 dict(process="r01-v5-find_with_log-1-pool", exitCode="timeout", seconds=300.0)]
        text, problems = REPORT.write_throughput(self.directory, self.environment(order))
        self.assertEqual(2, len(problems))
        for problem in problems:
            self.assertIn(problem, text)

    def test_throughput_order(self):
        libraries = ["v5", "before", "after"]
        first, second = (RUNNER.processes(n, "reads", libraries, "") for n in (1, 2))
        self.assertEqual(48, len({name for name, _, _ in first}))
        self.assertEqual(["v5", "before", "after"], [library for _, library, _ in first[:3]])
        self.assertEqual(["before", "after", "v5"], [library for _, library, _ in second[:3]])
        self.assertNotEqual(first[0][2], second[0][2])
        self.assertEqual(48, len(RUNNER.processes(1, "scaling", libraries, "")))
        durable = RUNNER.processes(1, "inserts_durable", libraries, "")
        self.assertEqual({"before", "after"}, {library for _, library, _ in durable})
        self.assertTrue(all("--durable" in arguments for _, _, arguments in durable))


if __name__ == "__main__":
    unittest.main()
