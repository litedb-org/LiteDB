#!/usr/bin/env bash
# D-27 (owner decision 2026-12-21, "Add 32 bit support, then warn"): 32-bit ARM Linux takes native admission.
# The tests built on the x64 runner (the IL is the same) run in an arm32v7 container under QEMU binfmt, one
# VSTest session per focused selection, each under tests.runsettings' 300 s session bound:
#   layout          NativeStatLayout_Tests (fstat fields against the stat command), StorageClassification_Tests,
#                   UnstableIdentityAdmission_Tests (on musl without its one test that starts a .NET child, the
#                   rebuild rekey across processes: see cross-process)
#   opt-in          UnsafeSharedStorage_Tests (refusals, the opt-in, the trial lock, the ABI-less D-27 path)
#   cross-process   RealStorageAdmission_Tests.Local_storage_gets_native_admission_across_processes on the
#                   runner's own disk: native admission, child processes refused while it is held, rebuild
#                   rekey, D-24 read-only coexistence. glibc only: under QEMU every .NET process on musl takes
#                   about 20 s to start (17-18 s on hosted runners), the test's fixed bound for one child.
# Then, with the mvcc-probe harness (each process bounded by `timeout`):
#   lock-record     an arm32 process holds the database: the host kernel's /proc/locks shows its OFD write lock on
#                   the admission byte (long.MaxValue - 4096), so QEMU passed the 32-bit struct flock64 through intact
#   same-arch       a second arm32 process is refused next to an arm32 holder (Direct and read-only)
#   read-only       D-24: arm32 and x64 read-only processes coexist with an arm32 read-only holder; a writer is refused
#   cross-arch      an x64 process on the runner and the arm32 process refuse each other, in both directions
# The abi-less leg (ubuntu:18.04, glibc 2.27: no fcntl64, so no native lock ABI) runs a real D-27 process instead,
# with the .NET 8 SDK copied in from the arm32 SDK image: RealStorageAdmission_Tests.A_platform_without_the_native_
# lock_abi_... (opens, one warning, no .litedb-admission directory), and /proc/locks shows no lock on the admission
# byte while it holds the database.
# usage: storage-linux-arm32.sh <glibc|musl|abi-less> <image>
set -euo pipefail

libc=$1
image=$2
out="$PWD/artifacts/storage-linux-arm32-$libc"
dir="$PWD/artifacts/arm32-storage-$libc"
work="$PWD/artifacts/arm32-work-$libc"
mkdir -p "$out" "$dir" "$work"
fs=$(findmnt -n -o FSTYPE -T "$dir")
dll=LiteDB.Tests/bin/Release/net8.0/LiteDB.Tests.dll
harness="$PWD/LiteDB.Tests/bin/Release/net8.0/mvcc-probe/SharedMutexHarness.dll"
tests=LiteDB.Tests.Engine
admission=9223372036854771711 # long.MaxValue - 4096

summary() { echo "$1" >> "${GITHUB_STEP_SUMMARY:-/dev/null}"; echo "$1"; }

docker pull -q --platform linux/arm/v7 "$image"
# .NET's named mutexes (NuGet-Migrations in `dotnet test`) fail for a uid without a passwd entry: give the
# runner's uid one inside the container.
docker run --rm --platform linux/arm/v7 --name "litedb-arm32-$libc-passwd" --entrypoint cat "$image" /etc/passwd > "$work/passwd"
echo "runner:x:$(id -u):$(id -g):runner:/tmp:/bin/sh" >> "$work/passwd"
# Under QEMU user mode (10.2) the VSTest host crashes with W^X double mapping on (TargetInvocationException,
# SIGABRT/SIGSEGV, "COM is not supported"); it runs with it off. Tiered compilation is off too: it rewrites code at
# run time, the likely trigger of an intermittent QEMU Thumb translator assertion (`pc_next & 1`).
extra=(-e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 -e DOTNET_EnableWriteXorExecute=0 -e DOTNET_TieredCompilation=0)
if [ "$libc" = abi-less ]; then
  # ubuntu:18.04 has no .NET: take the SDK from the arm32 SDK image; no ICU there, so invariant globalization.
  # The test host needs OpenSSL (1.1 on 18.04): download the armhf package and unpack it on the runner.
  mkdir -p "$work/debs" "$work/ssl"
  docker run --rm --init --platform linux/arm/v7 --name "litedb-arm32-$libc-ssl" -v "$work:$work" -w "$work/debs" "$image" \
    sh -c 'apt-get update -qq && apt-get download -qq libssl1.1'
  for deb in "$work"/debs/libssl1.1_*.deb; do dpkg-deb -x "$deb" "$work/ssl"; done
  ls "$work"/ssl/usr/lib/arm-linux-gnueabihf/libssl.so.1.1 > /dev/null
  sdk_image=mcr.microsoft.com/dotnet/sdk:8.0-bookworm-slim
  docker pull -q --platform linux/arm/v7 "$sdk_image"
  docker rm -f "litedb-arm32-$libc-sdk" > /dev/null 2>&1 || true
  docker create --platform linux/arm/v7 --name "litedb-arm32-$libc-sdk" "$sdk_image" true > /dev/null
  docker cp "litedb-arm32-$libc-sdk:/usr/share/dotnet" "$work/dotnet" > /dev/null
  docker rm "litedb-arm32-$libc-sdk" > /dev/null
  extra+=(-e DOTNET_ROOT="$work/dotnet" -e PATH="$work/dotnet:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"
    -e DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 -e LD_LIBRARY_PATH="$work/ssl/usr/lib/arm-linux-gnueabihf")
fi
# --init: a process that aborts under QEMU re-raises the signal after its core dump; as the container's PID 1 it
# ignores it and hangs until the job times out (seen on the hosted runner, reproduced locally). No core files.
arm() { # name, then docker run arguments (unique names: some calls run in subshells or the background)
  local name=$1; shift
  docker run --rm --init --ulimit core=0 --platform linux/arm/v7 --name "litedb-arm32-$libc-$name-$(date +%s%N)" --user "$(id -u):$(id -g)" \
    -v "$work/passwd:/etc/passwd:ro" -v "$PWD:$PWD" -w "$PWD" -e HOME=/tmp "${extra[@]}" "$@"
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
if [ "$libc" = abi-less ] && [[ "$libc_line" != *" 2.27"* ]]; then echo "::error::The abi-less leg needs glibc 2.27, got: $libc_line"; exit 1; fi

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

# hold <arm|x64> <db>: start a process that holds <db> open for Direct writing until hold_release; waits for "ready".
hold() { # <arm|x64> <db> [mode, default direct-host-hold]
  local where=$1 db=$2 mode=${3:-direct-host-hold}
  rm -f "$work/hold.in" "$work/hold.out"; mkfifo "$work/hold.in"
  hold_name="hold-$(date +%s%N)"
  if [ "$where" = arm ]; then
    arm "$hold_name" -i "$image" timeout 280 dotnet "$harness" mvcc "$mode" "$db" - < "$work/hold.in" > "$work/hold.out" 2>&1 &
  else
    timeout 280 dotnet "$harness" mvcc "$mode" "$db" - < "$work/hold.in" > "$work/hold.out" 2>&1 &
  fi
  holder=$!
  exec 3> "$work/hold.in"
  for _ in $(seq 1 240); do grep -q '^ready' "$work/hold.out" && return 0; kill -0 "$holder" 2> /dev/null || break; sleep 1; done
  cat "$work/hold.out"; hold_kill; return 1
}
# A holder that never reported ready: stop it now (bounded), not at its own 280 s timeout.
hold_kill() {
  exec 3>&- || true
  docker ps -q --filter "name=litedb-arm32-$libc-$hold_name-" | xargs -r docker kill > /dev/null 2>&1 || true
  pkill -TERM -P "$holder" 2> /dev/null || true # the docker client (arm) or timeout (x64) under the job's subshell
  kill "$holder" 2> /dev/null || true
  for _ in $(seq 1 20); do kill -0 "$holder" 2> /dev/null || break; sleep 1; done
  pkill -KILL -P "$holder" 2> /dev/null || true
  kill -9 "$holder" 2> /dev/null || true
  wait "$holder" 2> /dev/null || true
}
hold_release() {
  echo >&3 || true; exec 3>&-
  wait "$holder" && grep -q '^done' "$work/hold.out" || { cat "$work/hold.out"; return 1; }
}
# probe <arm|x64> <mode> <db>: run one harness mode in a fresh process; it throws unless the open behaves as named.
probe() {
  local where=$1 mode=$2 db=$3
  if [ "$where" = arm ]; then arm "probe" "$image" timeout 200 dotnet "$harness" mvcc "$mode" "$db" -
  else timeout 120 dotnet "$harness" mvcc "$mode" "$db" -; fi
}
# The admission-byte record of <db> in the host kernel's lock table.
lock_record() { grep -E "^[0-9]+: OFDLCK +ADVISORY +[A-Z]+ +-?[0-9]+ +[0-9a-f]+:[0-9a-f]+:$(stat -c %i "$1") $admission $admission\$" /proc/locks || true; }
step() { # name description command...
  local name=$1 what=$2; shift 2
  echo "::group::$name: $what"
  if "$@"; then summary "| $name | $what | passed |"; else summary "| $name | $what | FAILED |"; failed=1; fi
  echo "::endgroup::"
}

lock_record_step() {
  local db="$dir/lock-record.db" record
  rm -f "$db"*
  hold arm "$db" || return 1
  record=$(lock_record "$db"); echo "/proc/locks: ${record:-<none>}"
  hold_release || return 1
  [[ "$record" == *" OFDLCK "*" WRITE "* ]] || { echo "::error::No OFD write lock on the admission byte from the arm32 holder."; return 1; }
}
same_arch_step() {
  local db="$dir/same-arch.db"
  rm -f "$db"*
  hold arm "$db" || return 1
  probe arm direct-host-direct-refused "$db" || { hold_release; return 1; }
  probe arm direct-host-readonly-direct-refused "$db" || { hold_release; return 1; }
  hold_release
}
read_only_step() (
  # D-24: read-only Direct processes coexist next to an arm32 read-only holder; a writer is refused there. One file is
  # opened by both architectures, so every process runs with invariant globalization: a file's collation stamp
  # belongs to the ICU of the process that created it, and the container's differs from the runner's.
  export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1
  extra+=(-e DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1)
  local db="$dir/read-only.db"
  rm -f "$db"*
  probe arm direct-host-direct-open "$db" || return 1
  hold arm "$db" direct-host-readonly-hold || return 1
  probe arm direct-host-readonly-direct-open "$db" || { hold_release; return 1; }
  probe x64 direct-host-readonly-direct-open "$db" || { hold_release; return 1; }
  probe arm direct-host-direct-refused "$db" || { hold_release; return 1; }
  hold_release
)
cross_arch_step() {
  # One file per direction: a file's index collation belongs to the process that created it (ICU differs).
  local arm_db="$dir/cross-arch-arm.db" x64_db="$dir/cross-arch-x64.db"
  rm -f "$arm_db"* "$x64_db"*
  hold arm "$arm_db" || return 1
  probe x64 direct-host-direct-refused "$arm_db" || { hold_release; return 1; }
  probe x64 direct-host-readonly-direct-refused "$arm_db" || { hold_release; return 1; }
  hold_release || return 1
  hold x64 "$x64_db" || return 1
  probe arm direct-host-direct-refused "$x64_db" || { hold_release; return 1; }
  probe arm direct-host-readonly-direct-refused "$x64_db" || { hold_release; return 1; }
  hold_release || return 1
  probe arm direct-host-direct-open "$arm_db" && probe x64 direct-host-direct-open "$x64_db"
}
abi_less_lock_step() {
  local db="$dir/abi-less.db" record
  rm -f "$db"*
  hold arm "$db" || return 1
  record=$(lock_record "$db"); echo "/proc/locks: ${record:-<none>}"
  hold_release || return 1
  [ -z "$record" ] || { echo "::error::A process without the native lock ABI took the admission lock: $record"; return 1; }
  [ ! -e "$dir/.litedb-admission" ] || { echo "::error::A .litedb-admission directory was created without the ABI."; return 1; }
}

if [ "$libc" = abi-less ]; then
  session abi-less "FullyQualifiedName~$tests.RealStorageAdmission_Tests.A_platform_without_the_native_lock_abi" \
    -e LITEDB_STORAGE_DIR="$dir" -e LITEDB_STORAGE_EXPECT=abi-less -e LITEDB_STORAGE_FS="$fs"
  step no-lock "no OFD lock on the admission byte and no \`.litedb-admission\` while a glibc 2.27 process holds the file" abi_less_lock_step
  exit $failed
fi

layout="FullyQualifiedName~LiteDB.Internals.NativeStatLayout_Tests|FullyQualifiedName~$tests.StorageClassification_Tests|FullyQualifiedName~$tests.UnstableIdentityAdmission_Tests"
# musl: no test that starts a .NET child process (about 20 s to start under QEMU, the tests' bound for one child).
[ "$libc" = glibc ] || layout="($layout)&FullyQualifiedName!~$tests.UnstableIdentityAdmission_Tests.Facades_join_after_a_rebuild_and_other_processes_stay_excluded"
session layout "$layout"
session opt-in "FullyQualifiedName~$tests.UnsafeSharedStorage_Tests"
if [ "$libc" = glibc ]; then
  session cross-process "FullyQualifiedName~$tests.RealStorageAdmission_Tests.Local_storage_gets_native_admission_across_processes" \
    -e LITEDB_STORAGE_DIR="$dir" -e LITEDB_STORAGE_EXPECT=native -e LITEDB_STORAGE_FS="$fs"
else
  summary "| cross-process | not run on musl: each .NET process starts in about 20 s under QEMU, the test's bound for one child. The steps below cover, across musl processes: the lock record, writer and read-only refusal next to a writer, D-24 read-only coexistence, and x64 refusal both ways. Not covered on musl: the rebuild rekey and the in-process join | - |"
fi
step lock-record "arm32 holder: \`/proc/locks\` shows its OFD write lock at $admission" lock_record_step
step same-arch "a second arm32 process is refused next to an arm32 holder (Direct and read-only)" same_arch_step
step read-only "D-24: arm32 and x64 read-only opens coexist with an arm32 read-only holder; an arm32 writer is refused" read_only_step
step cross-arch "x64 and arm32 processes refuse each other's Direct open, both directions" cross_arch_step
exit $failed
