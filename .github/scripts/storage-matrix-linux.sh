#!/usr/bin/env bash
# docs/storage-support.md: RealStorageAdmission_Tests on real Linux mounts, one test session per mount.
#   exFAT, vfat (loop images)            local: native admission, cross-process exclusion, D-24
#   bindfs default                       virtual: refused, opens with the opt-in, locks enforced within the mount
#   bindfs --enable-lock-forwarding      virtual: as above, and the SETLK trial sees the ignored locks
#   loopback NFS (best effort)           network: refused, opens with the opt-in
# Every session selects only the tests that apply to its mount, so check_trx_executed.py
# (no skipped test, at least one executed) holds for each.
set -euo pipefail

SUDO=sudo
[ "$(id -u)" = 0 ] && SUDO=
out="$PWD/artifacts/storage-matrix"
mkdir -p "$out"
uid=$(id -u)
gid=$(id -g)
root=$(mktemp -d /tmp/litedb-storage.XXXXXX)
mounts=()

cleanup() {
  for ((i = ${#mounts[@]} - 1; i >= 0; i--)); do
    fusermount3 -u "${mounts[$i]}" 2>/dev/null || $SUDO umount "${mounts[$i]}" 2>/dev/null || true
  done
}
trap cleanup EXIT

$SUDO apt-get update -qq
$SUDO apt-get install -y -qq exfatprogs dosfstools bindfs fuse3 >/dev/null

image() { # name mkfs
  local dir="$root/$1" img="$root/$1.img"
  truncate -s 64M "$img"
  $SUDO "$2" "$img" >/dev/null
  mkdir -p "$dir"
  $SUDO mount -o "loop,uid=$uid,gid=$gid" "$img" "$dir"
  mounts+=("$dir")
}

image exfat mkfs.exfat
image vfat mkfs.vfat
mkdir -p "$root/backing" "$root/bindfs" "$root/bindfs-forward"
bindfs "$root/backing" "$root/bindfs"
mounts+=("$root/bindfs")
bindfs --multithreaded --enable-lock-forwarding "$root/backing" "$root/bindfs-forward"
mounts+=("$root/bindfs-forward")

nfs=
if $SUDO apt-get install -y -qq nfs-kernel-server >/dev/null 2>&1; then
  export_dir="$root/nfs-export"
  mkdir -p "$export_dir" "$root/nfs"
  chmod 777 "$export_dir"
  echo "$export_dir 127.0.0.1(rw,sync,no_subtree_check,no_root_squash,insecure)" | $SUDO tee /etc/exports >/dev/null
  if $SUDO exportfs -ra && $SUDO systemctl restart nfs-kernel-server &&
     $SUDO mount -t nfs -o vers=4.2 "127.0.0.1:$export_dir" "$root/nfs"; then
    mounts+=("$root/nfs")
    nfs=1
  fi
fi
[ -n "$nfs" ] || echo "::warning::Loopback NFS could not be set up on this runner; the NFS session did not run."

grep "$root" /proc/self/mountinfo

tests="FullyQualifiedName~LiteDB.Tests.Engine.RealStorageAdmission_Tests"
native="$tests.Local_storage_gets_native_admission_across_processes"
refused="$tests.Network_and_virtual_storage_is_refused_unless_opted_in"
probe="$tests.The_enforcement_probe_detects_storage_that_grants_a_conflicting_lock"

failed=0
session() { # name dir expect locks filter
  local name=$1 dir=$2 fs
  fs=$(findmnt -n -o FSTYPE --mountpoint "$dir")
  echo "::group::$name ($fs, expect $3${4:+, locks $4})"
  LITEDB_STORAGE_DIR="$dir" LITEDB_STORAGE_EXPECT="$3" LITEDB_STORAGE_FS="$fs" LITEDB_STORAGE_LOCKS="$4" \
    dotnet test LiteDB.Tests/LiteDB.Tests.csproj --configuration Release --framework net8.0 --no-build \
      /p:TestingEnabled=true --settings tests.runsettings --logger "trx;LogFileName=$name.trx" \
      --results-directory "$out" --filter "$5" || failed=1
  echo "::endgroup::"
  python3 .github/scripts/check_trx_executed.py "$out/$name.trx" "Storage matrix $name" || failed=1
}

session exfat "$root/exfat" native "" "$native"
session vfat "$root/vfat" native "" "$native"
session bindfs "$root/bindfs" virtual enforced "$refused|$probe"
session bindfs-lock-forwarding "$root/bindfs-forward" virtual ignored "$refused|$probe"
[ -z "$nfs" ] || session nfs "$root/nfs" network "" "$refused"
exit $failed
