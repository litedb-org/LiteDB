#!/usr/bin/env bash
# D-27 (owner decision 2026-12-21, "Add 32 bit support, then warn"): 32-bit ARM Linux takes native admission.
# The tests built on the x64 runner (the IL is the same) run in an arm32v7 container under QEMU binfmt, one
# VSTest session per focused selection, each under tests.runsettings' 300 s session bound:
#   layout          NativeStatLayout_Tests (fstat fields against the stat command), StorageClassification_Tests,
#                   UnstableIdentityAdmission_Tests
#   opt-in          UnsafeSharedStorage_Tests (refusals, the opt-in, the trial lock, the ABI-less D-27 path)
#   cross-process   RealStorageAdmission_Tests.Local_storage_gets_native_admission_across_processes on the
#                   runner's own disk: native admission, child processes refused while it is held, rebuild
#                   rekey, D-24 read-only coexistence
# usage: storage-linux-arm32.sh <glibc|musl> <image>
set -euo pipefail

libc=$1
image=$2
out="$PWD/artifacts/storage-linux-arm32-$libc"
dir="$PWD/artifacts/arm32-storage-$libc"
mkdir -p "$out" "$dir"
fs=$(findmnt -n -o FSTYPE -T "$dir")
dll=LiteDB.Tests/bin/Release/net8.0/LiteDB.Tests.dll
tests=LiteDB.Tests.Engine

summary() { echo "$1" >> "${GITHUB_STEP_SUMMARY:-/dev/null}"; echo "$1"; }

docker pull -q --platform linux/arm/v7 "$image"
arm() { # name, then docker run arguments
  local name=$1; shift
  docker run --rm --platform linux/arm/v7 --name "litedb-arm32-$libc-$name" --user "$(id -u):$(id -g)" \
    -v "$PWD:$PWD" -w "$PWD" -e HOME=/tmp -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 "$@"
}
machine=$(arm uname "$image" uname -m)
libc_line=$(arm ldd "$image" sh -c 'ldd --version 2>&1 | head -n 1' || true)
summary "### Storage admission (linux-arm, $libc)"
summary ""
summary "Container \`$image\` (linux/arm/v7 under QEMU): \`uname -m\` = $machine; $libc_line. Database directory on the runner's $fs disk."
summary ""
summary "| Session | Selection | Result |"
summary "| --- | --- | --- |"
if [ "$machine" != armv7l ] && [ "$machine" != armv8l ]; then echo "::error::Expected a 32-bit ARM container, got $machine."; exit 1; fi

failed=0
session() { # name filter [docker -e arguments]
  local name=$1 filter=$2; shift 2
  echo "::group::$name: $filter"
  arm "$name" "$@" "$image" dotnet test "$dll" --settings tests.runsettings \
    --logger "trx;LogFileName=$name.trx" --results-directory "$out" --filter "$filter" || failed=1
  echo "::endgroup::"
  if python3 .github/scripts/check_trx_executed.py "$out/$name.trx" "linux-arm $libc $name"; then
    summary "| $name | \`$filter\` | passed |"
  else
    summary "| $name | \`$filter\` | FAILED |"
    failed=1
  fi
}

session layout "FullyQualifiedName~LiteDB.Internals.NativeStatLayout_Tests|FullyQualifiedName~$tests.StorageClassification_Tests|FullyQualifiedName~$tests.UnstableIdentityAdmission_Tests"
session opt-in "FullyQualifiedName~$tests.UnsafeSharedStorage_Tests"
session cross-process "FullyQualifiedName~$tests.RealStorageAdmission_Tests.Local_storage_gets_native_admission_across_processes" \
  -e LITEDB_STORAGE_DIR="$dir" -e LITEDB_STORAGE_EXPECT=native -e LITEDB_STORAGE_FS="$fs"
exit $failed
