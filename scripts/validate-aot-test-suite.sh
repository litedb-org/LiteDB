#!/usr/bin/env bash
#
# Runs the LiteDB.Tests suite through LiteDB.AotTestHost as a Native AOT binary, and every test that fails there
# once more as a regular JIT application. A test that passes under the JIT and fails as Native AOT must be listed,
# with its category, in LiteDB.AotTestHost/known-aot-differences.tsv; any other such test fails the gate. A test
# that fails in both modes must be listed for this runtime identifier, with the reason, in
# LiteDB.AotTestHost/known-host-failures.tsv: no other job runs the suite on Alpine/musl, so a defect there would
# otherwise only be printed. Only the failing tests need a JIT outcome to be classified, so the JIT build runs just
# those (the whole suite runs under the JIT in the ordinary test jobs); it lists every test it discovers, which the
# Native AOT run must match. On Unix the exact Shared/coordinated rejection is accepted whatever the JIT outcome, so
# those tests are not run again.
#
# The runner records an exception that escapes a thread a test started as that test's failure and continues
# with the next test (LiteDB.AotTestHost/Supervisor.cs), so one such test cannot end the run.
#
#   TARGET_FRAMEWORK     net8.0 (default) or net10.0
#   RUNTIME_IDENTIFIER   defaults to the host
#   AOT_TEST_SHARD       i/n: run every n-th test class only (both modes), so n jobs cover the suite. Default: all.
set -euo pipefail
export LC_ALL=C

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
project="$repo_root/LiteDB.AotTestHost/LiteDB.AotTestHost.csproj"
known_file="$repo_root/LiteDB.AotTestHost/known-aot-differences.tsv"
host_file="$repo_root/LiteDB.AotTestHost/known-host-failures.tsv"
target_framework="${TARGET_FRAMEWORK:-net8.0}"
executable="LiteDB.Tests"

case "$(uname -s)" in
    Linux*)
        host_os="linux"
        if [ -f /etc/alpine-release ] || (ldd --version 2>&1 || true) | grep -qi musl; then
            host_os="linux-musl"
        fi
        ;;
    Darwin*) host_os="osx" ;;
    MINGW* | MSYS* | CYGWIN*)
        host_os="win"
        executable="$executable.exe"
        # The Native AOT targets locate the MSVC linker through vswhere.exe, which Git Bash does not have on PATH.
        PATH="$PATH:/c/Program Files (x86)/Microsoft Visual Studio/Installer"
        ;;
    *) printf '[AOT-TESTS] Unsupported host: %s\n' "$(uname -s)" >&2; exit 1 ;;
esac

case "$(uname -m)" in
    x86_64 | amd64) host_arch="x64" ;;
    aarch64 | arm64) host_arch="arm64" ;;
    *) printf '[AOT-TESTS] Unsupported architecture: %s\n' "$(uname -m)" >&2; exit 1 ;;
esac

runtime_identifier="${RUNTIME_IDENTIFIER:-$host_os-$host_arch}"
shard="${AOT_TEST_SHARD:-}"
shard_label=""
if [ -n "$shard" ]; then
    case "$shard" in
        [1-9]/[1-9] | [1-9]/[1-9][0-9] | [1-9][0-9]/[1-9][0-9]) ;;
        *) printf '[AOT-TESTS] AOT_TEST_SHARD must be i/n, not %s\n' "$shard" >&2; exit 1 ;;
    esac
    export AOT_TEST_SHARD="$shard"
    shard_label=", shard $shard"
fi
output_root="$repo_root/artifacts/aot-test-suite/$target_framework-$runtime_identifier${shard:+-shard-${shard%/*}-of-${shard#*/}}"

rm -rf -- "$output_root"
mkdir -p "$output_root"

publish() {
    local mode="$1"
    shift

    printf '[AOT-TESTS] Publishing %s mode (%s, %s%s).\n' "$mode" "$target_framework" "$runtime_identifier" "$shard_label"
    dotnet publish "$project" \
        --configuration Release \
        --runtime "$runtime_identifier" \
        --self-contained true \
        --output "$output_root/$mode" \
        -p:HostTargetFramework="$target_framework" \
        "$@" > "$output_root/$mode.publish.log" 2>&1 || { tail -n 40 "$output_root/$mode.publish.log" >&2; exit 1; }
}

# run <mode> [what]: runs the published suite (or, with AOT_TEST_NAMES set, the named tests) into <mode>.tsv.
run() {
    local mode="$1"

    printf '[AOT-TESTS] Running %s mode%s.\n' "$mode" "${2:+ ($2)}"
    # Not piped: a pipeline would report the status of its last command and hide a crash or a timeout.
    local status=0
    "$output_root/$mode/$executable" "$output_root/$mode.tsv" > "$output_root/$mode.run.log" 2>&1 || status=$?
    tail -n 3 "$output_root/$mode.run.log"

    if [ "$status" -ne 0 ] || [ ! -s "$output_root/$mode.tsv" ]; then
        printf '[AOT-TESTS] FAILED: the %s run ended with exit code %s before completing the suite.\n' "$mode" "$status" >&2
        grep -E '^(TIMEOUT|Unhandled)' "$output_root/$mode.run.log" >&2 || tail -n 20 "$output_root/$mode.run.log" >&2
        exit 1
    fi
}

# Test names with the given outcome, sorted for comm.
names() {
    awk -F '\t' -v outcome="$1" '$1 == outcome { print $2 }' "$2" | tr -d '\r' | sort -u
}

publish regular -p:PublishAot=false
printf '[AOT-TESTS] Listing the tests the regular build discovers.\n'
AOT_TEST_LIST=1 "$output_root/regular/$executable" "$output_root/regular.list" > "$output_root/regular.list.log" 2>&1 ||
    { tail -n 20 "$output_root/regular.list.log" >&2; exit 1; }
publish native-aot

# The compact unwind table of a macOS binary has 24 bits for the place of a method in __eh_frame. The .NET 8 runtime
# searches that section from its start for every method behind 16 MB, also in the signal handler that stops a thread
# for the garbage collector: such a run takes hours or hangs (docs/AOT.md). Say so instead.
if [[ "$target_framework" == net8.0 && "$runtime_identifier" == osx-* ]]; then
    unwind_bytes=$(($(otool -l "$output_root/native-aot/$executable" |
        awk '$1 == "sectname" { found = $2 == "__eh_frame" } found && $1 == "size" { print $2; exit }')))
    printf '[AOT-TESTS] Unwind data: %s of 16777216 bytes.\n' "$unwind_bytes"
    if [ "$unwind_bytes" -gt 16777216 ]; then
        printf '[AOT-TESTS] FAILED: too much unwind data for the .NET 8 runtime on macOS. Use SelectPlain (LiteDB.Tests/Utils/PlainSelect.cs).\n' >&2
        exit 1
    fi
fi
run native-aot

tr -d '\r' < "$output_root/regular.list" | sort -u > "$output_root/regular.names"
cut -f 2 "$output_root/native-aot.tsv" | tr -d '\r' | sort -u > "$output_root/native-aot.names"
names Fail "$output_root/native-aot.tsv" > "$output_root/native-aot.fail"
# unix-aot-guard-masked entries fail only because a Unix Native AOT guard refusal stayed out of the failure, so
# they do not excuse a failure on Windows, where Shared connections are supported under Native AOT.
case "$runtime_identifier" in
    linux-* | osx-*) unix_guard=1 ;;
    *) unix_guard=0 ;;
esac
grep -v '^#' "$known_file" | tr -d '\r' |
    awk -F '\t' -v unix_guard="$unix_guard" 'NF >= 2 && (unix_guard || $1 != "unix-aot-guard-masked") { print $2 }' |
    sort -u > "$output_root/known.names"
# The first column is a runtime identifier or its prefix up to a dash: win, linux-musl, linux-musl-x64.
tr -d '\r' < "$host_file" |
    awk -F '\t' -v runtime="$runtime_identifier" '!/^#/ && $3 != "" && index(runtime "-", $1 "-") == 1 { print $2 }' |
    sort -u > "$output_root/known-host.names"

# Unix Native AOT deliberately rejects Shared/coordinator opens before file access.
# Only that exact guard diagnostic is a supported platform rejection; arbitrary
# PlatformNotSupportedException failures and Windows failures still fail this gate.
: > "$output_root/platform-rejected.names"
case "$runtime_identifier" in
    linux-* | osx-*)
        awk -F '\t' '$1 == "Fail" && index($3, "PlatformNotSupportedException: Shared and coordinated connections are not supported on Unix in an application without dynamic code (Native AOT, or Mono full AOT as on iOS) because named mutexes do not synchronize across processes there. Use a direct connection with exclusive process ownership.") { print $2 }' \
            "$output_root/native-aot.tsv" | tr -d '\r' | sort -u > "$output_root/platform-rejected.names"
        ;;
esac

# The JIT outcome of every other Native AOT failure decides whether it is an AOT difference.
comm -23 "$output_root/native-aot.fail" "$output_root/platform-rejected.names" > "$output_root/jit-candidates.names"
if [ -s "$output_root/jit-candidates.names" ]; then
    AOT_TEST_NAMES="$output_root/jit-candidates.names" run regular "$(wc -l < "$output_root/jit-candidates.names" | tr -d ' ') tests that failed as Native AOT"
else
    : > "$output_root/regular.tsv"
fi
names Pass "$output_root/regular.tsv" > "$output_root/regular.pass"
names Fail "$output_root/regular.tsv" > "$output_root/regular.fail"
# Neither a failure nor a skip under the JIT explains a Native AOT failure.
comm -23 "$output_root/jit-candidates.names" "$output_root/regular.pass" |
    comm -23 - "$output_root/known-host.names" > "$output_root/both-modes.names"

# Every test the JIT build discovers has to be discovered by the Native AOT build as well.
comm -23 "$output_root/regular.names" "$output_root/native-aot.names" > "$output_root/undiscovered.names"
comm -12 "$output_root/regular.pass" "$output_root/native-aot.fail" > "$output_root/aot-only.names"
comm -23 "$output_root/aot-only.names" "$output_root/known.names" | \
    comm -23 - "$output_root/platform-rejected.names" > "$output_root/unexpected.names"
# Only listed tests this run discovered: a shard does not report the other shard's entries.
comm -13 "$output_root/aot-only.names" "$output_root/known.names" | \
    comm -12 - "$output_root/native-aot.names" > "$output_root/stale.names"

# Timing-sensitive tests can fail once for reasons unrelated to AOT: give each unexpected failure one more run.
: > "$output_root/confirmed.names"
while IFS= read -r name; do
    [ -n "$name" ] || continue
    # A crashed retry must not reuse a previous result or be mistaken for a pass.
    : > "$output_root/retry.tsv"
    retry_status=0
    "$output_root/native-aot/$executable" "$output_root/retry.tsv" "$name" > "$output_root/retry.run.log" 2>&1 || retry_status=$?
    if [ "$retry_status" -eq 0 ] && awk -F '\t' -v name="$name" '$2 == name && $1 == "Pass" { found = 1 } END { exit !found }' "$output_root/retry.tsv"; then
        printf '[AOT-TESTS] Flaky, passed on retry: %s\n' "$name"
    else
        printf '%s\n' "$name" >> "$output_root/confirmed.names"
        tail -n 10 "$output_root/retry.run.log"
    fi
done < "$output_root/unexpected.names"

printf '[AOT-TESTS] native-aot: %s tests, %s passed, %s failed, of which %s are known differences; regular: %s of the failures pass under the JIT.\n' \
    "$(wc -l < "$output_root/native-aot.names" | tr -d ' ')" \
    "$(names Pass "$output_root/native-aot.tsv" | wc -l | tr -d ' ')" \
    "$(wc -l < "$output_root/native-aot.fail" | tr -d ' ')" \
    "$(comm -12 "$output_root/aot-only.names" "$output_root/known.names" | wc -l | tr -d ' ')" \
    "$(wc -l < "$output_root/regular.pass" | tr -d ' ')"

if [ -s "$output_root/regular.fail" ]; then
    printf '[AOT-TESTS] Native AOT failures that also fail under the JIT (not AOT differences):\n'
    awk -F '\t' '$1 == "Fail" { printf "    %s\n        %s\n", $2, $3 }' "$output_root/regular.tsv"
fi

if [ -s "$output_root/platform-rejected.names" ]; then
    printf '[AOT-TESTS] Unsupported Unix Native AOT connections rejected before file access (%s tests; not passes):\n' \
        "$(wc -l < "$output_root/platform-rejected.names" | tr -d ' ')"
    sed 's/^/    /' "$output_root/platform-rejected.names"
fi

if [ -s "$output_root/stale.names" ]; then
    # Not an error: which generic instantiations have native code can differ between platforms and runtimes.
    printf '[AOT-TESTS] Listed as known differences but not failing here:\n'
    sed 's/^/    /' "$output_root/stale.names"
fi

failed=0

if [ -s "$output_root/undiscovered.names" ]; then
    printf '[AOT-TESTS] FAILED: tests missing from the Native AOT run:\n' >&2
    sed 's/^/    /' "$output_root/undiscovered.names" >&2
    failed=1
fi

if [ -s "$output_root/confirmed.names" ]; then
    printf '[AOT-TESTS] FAILED: tests that pass under the JIT and fail as Native AOT without being listed in %s:\n' "${known_file#"$repo_root"/}" >&2
    while IFS= read -r name; do
        awk -F '\t' -v name="$name" '$2 == name { printf "    %s\n        %s\n", $2, $3 }' "$output_root/native-aot.tsv" >&2
    done < "$output_root/confirmed.names"
    failed=1
fi

if [ -s "$output_root/both-modes.names" ]; then
    printf '[AOT-TESTS] FAILED: tests that fail as Native AOT and do not pass under the JIT, not listed for %s in %s:\n' "$runtime_identifier" "${host_file#"$repo_root"/}" >&2
    while IFS= read -r name; do
        awk -F '\t' -v name="$name" '$2 == name { printf "    %s\n        %s\n", $2, $3 }' "$output_root/native-aot.tsv" >&2
    done < "$output_root/both-modes.names"
    failed=1
fi

[ "$failed" -eq 0 ] || exit 1

printf '[AOT-TESTS] Passed (%s, %s%s): every failure is a documented one or an explicit unsupported-platform rejection.\n' "$target_framework" "$runtime_identifier" "$shard_label"
