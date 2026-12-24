#!/usr/bin/env python3
"""Exercise the actual parity script with controlled runner failures, without compiling AOT."""

import os
from pathlib import Path
import shutil
import subprocess
import tempfile


def check_retry(outcome, shard=None, runtime=None):
    with tempfile.TemporaryDirectory(prefix="litedb-aot-gate-") as temporary:
        root = Path(temporary)
        (root / "scripts").mkdir()
        (root / "LiteDB.AotTestHost").mkdir()
        known = "reflection\tUnrelated.Known.Test\n"
        if outcome.startswith("unix_guard_masked"):
            known += "unix-aot-guard-masked\tLiteDB.Tests.Engine.Regression\n"
        (root / "LiteDB.AotTestHost/known-aot-differences.tsv").write_text(known)
        (root / "LiteDB.AotTestHost/known-host-failures.tsv").write_text(
            "# runtime\ttest\treason\n"
            "linux-musl\tLiteDB.Tests.Engine.Regression\tThe fixture is missing in this container.\n"
            "linux-arm64\tLiteDB.Tests.Engine.Regression\n")
        script = root / "scripts/validate-aot-test-suite.sh"
        shutil.copyfile(Path(__file__).with_name(script.name), script)
        tools = root / "tools"
        tools.mkdir()
        fake_dotnet = tools / "dotnet"
        fake_dotnet.write_text('''#!/usr/bin/env bash
set -eu
while [ "$1" != --output ]; do shift; done
mkdir -p "$2"
cp "$GATE_FIXTURE" "$2/LiteDB.Tests"
chmod +x "$2/LiteDB.Tests"
''')
        fake_dotnet.chmod(0o755)
        runner = root / "runner"
        runner.write_text('''#!/usr/bin/env bash
set -eu
name=LiteDB.Tests.Engine.Regression
case "$1" in
    */regular.list)
        printf '%s\n' "$name" > "$1"
        if [ "$RETRY_OUTCOME" = undiscovered ]; then printf 'LiteDB.Tests.Engine.OnlyUnderJit\n' >> "$1"; fi ;;
    */regular.tsv)
        if [ "$RETRY_OUTCOME" = baseline_fail ]; then
            printf 'Fail\t%s\tBaseline fixture missing\n' "$name" > "$1"
        elif [ "$RETRY_OUTCOME" = baseline_skip ]; then
            printf 'Skip\t%s\t\n' "$name" > "$1"
        else
            printf 'Pass\t%s\t\n' "$name" > "$1"
        fi ;;
    */native-aot.tsv)
        detail=""
        case "$RETRY_OUTCOME" in
            platform | platform_windows)
                detail="PlatformNotSupportedException: Shared and coordinated connections are not supported on Unix in an application without dynamic code (Native AOT, or Mono full AOT as on iOS) because named mutexes do not synchronize across processes there. Use a direct connection with exclusive process ownership." ;;
            unrelated_platform) detail="PlatformNotSupportedException: Something else is unsupported." ;;
        esac
        printf 'Fail\t%s\t%s\n' "$name" "$detail" > "$1" ;;
    */retry.tsv)
        case "$RETRY_OUTCOME" in
            crash) exit 137 ;;
            missing) exit 0 ;;
            pass_then_crash) printf 'Pass\t%s\t\n' "$name" > "$1"; exit 1 ;;
            pass) printf 'Pass\t%s\t\n' "$name" > "$1" ;;
            fail) printf 'Fail\t%s\t\n' "$name" > "$1" ;;
            skip) printf 'Skip\t%s\t\n' "$name" > "$1" ;;
        esac ;;
esac
''')
        environment = dict(os.environ, PATH=str(tools) + os.pathsep + os.environ["PATH"],
                           GATE_FIXTURE=str(runner), RETRY_OUTCOME=outcome,
                           TARGET_FRAMEWORK="net8.0", RUNTIME_IDENTIFIER=runtime or ("win-x64" if outcome.endswith("_windows") else "linux-x64"))
        if shard:
            environment["AOT_TEST_SHARD"] = shard
        result = subprocess.run(["bash", str(script)], env=environment, text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=30)
        expected = 0 if outcome in ("pass", "platform", "unix_guard_masked") and shard in (None, "2/3") else 1
        if outcome == "baseline_fail" and runtime == "linux-musl-x64":
            expected = 0  # Listed for linux-musl with a reason; not for linux-x64, and without a reason for linux-arm64.
        if result.returncode != expected:
            raise AssertionError(f"retry={outcome}: expected exit {expected}, got {result.returncode}\n{result.stdout}")
        if outcome == "baseline_fail" and "Baseline fixture missing" not in result.stdout:
            raise AssertionError(f"JIT baseline failure was not reported:\n{result.stdout}")
        if outcome == "platform" and "not passes" not in result.stdout:
            raise AssertionError(f"Platform rejection was not reported separately:\n{result.stdout}")
        if outcome == "platform" and "Running regular mode" in result.stdout:
            raise AssertionError(f"An exact Unix platform rejection was run again under the JIT:\n{result.stdout}")
        if outcome == "undiscovered" and "missing from the Native AOT run" not in result.stdout:
            raise AssertionError(f"A test only the JIT build discovers was not reported:\n{result.stdout}")
        if shard == "2/3" and "shard 2/3" not in result.stdout:
            raise AssertionError(f"The shard was not reported:\n{result.stdout}")
        print(f"PASS: retry={outcome}, shard={shard}, runtime={runtime}, gate exit={result.returncode}")


if __name__ == "__main__":
    for retry_outcome in ("pass", "fail", "crash", "missing", "skip", "pass_then_crash", "baseline_fail", "baseline_skip", "platform", "platform_windows",
                          "unrelated_platform", "undiscovered", "unix_guard_masked", "unix_guard_masked_windows"):
        check_retry(retry_outcome)
    check_retry("pass", shard="2/3")
    check_retry("pass", shard="0/2")
    check_retry("pass", shard="all")
    for host in ("linux-musl-x64", "linux-arm64", "win-x64"):
        check_retry("baseline_fail", runtime=host)
    # Listed as failing in both modes, so passing under the JIT makes it an AOT difference that is not listed.
    check_retry("fail", runtime="linux-musl-x64")
