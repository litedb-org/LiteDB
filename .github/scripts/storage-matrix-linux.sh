#!/usr/bin/env bash
# docs/storage-support.md: RealStorageAdmission_Tests on real Linux mounts, one test session per mount.
#   exFAT, vfat (loop images)            local: native admission, cross-process exclusion, D-24
#   ntfs-3g (loop image, fuseblk)        local: native admission behind the SETLK trial (D-30)
#   bindfs default                       virtual: refused, opens with the opt-in, locks enforced within the mount
#   bindfs --enable-lock-forwarding      virtual: as above, and the SETLK trial sees the ignored locks
#   loopback NFS                         network: refused, opens with the opt-in
# Every session selects only the tests that apply to its mount, so check_trx_executed.py
# (no skipped test, at least one executed) holds for each. Each session's outcome goes to the job
# summary. NFS is required: a runner that cannot serve it fails the job. Only a local run may set
# LITEDB_STORAGE_MATRIX_NO_NFS=1 (a container without systemd); the summary then says NOT RUN.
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
$SUDO apt-get install -y -qq exfatprogs dosfstools ntfs-3g bindfs fuse3 >/dev/null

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
# mount(8) attaches the image to a loop device, so ntfs-3g mounts a block device: fuseblk, not fuse.
mkdir -p "$root/ntfs-3g"
truncate -s 64M "$root/ntfs-3g.img"
mkntfs -F -Q -q "$root/ntfs-3g.img"
# Over another mount, as a systemd automount leaves its autofs below the drive: only the upper one counts.
$SUDO mount -t tmpfs tmpfs "$root/ntfs-3g"
mounts+=("$root/ntfs-3g")
$SUDO mount -t ntfs-3g -o "loop,uid=$uid,gid=$gid" "$root/ntfs-3g.img" "$root/ntfs-3g"
mounts+=("$root/ntfs-3g")
mkdir -p "$root/backing" "$root/bindfs" "$root/bindfs-forward"
# --no-allow-other: the tests run as the mounting user, and allow_other needs user_allow_other in /etc/fuse.conf.
bindfs --no-allow-other "$root/backing" "$root/bindfs"
mounts+=("$root/bindfs")
bindfs --no-allow-other --multithreaded --enable-lock-forwarding "$root/backing" "$root/bindfs-forward"
mounts+=("$root/bindfs-forward")

summary() { echo "$1" >> "${GITHUB_STEP_SUMMARY:-/dev/null}"; echo "$1"; }
summary "### Storage matrix (Linux)"
summary ""
summary "| Session | File system | Expect | Result |"
summary "| --- | --- | --- | --- |"

nfs=
if [ "${LITEDB_STORAGE_MATRIX_NO_NFS:-}" = 1 ]; then
  summary "| nfs | nfs4 | network | NOT RUN (LITEDB_STORAGE_MATRIX_NO_NFS=1, local run) |"
  if [ -n "${GITHUB_ACTIONS:-}" ]; then echo "::error::The NFS session is required in CI."; exit 1; fi
else
  $SUDO apt-get install -y -qq nfs-kernel-server >/dev/null
  export_dir="$root/nfs-export"
  mkdir -p "$export_dir" "$root/nfs"
  chmod 777 "$export_dir"
  echo "$export_dir 127.0.0.1(rw,sync,no_subtree_check,no_root_squash,insecure,fsid=1)" | $SUDO tee /etc/exports >/dev/null
  $SUDO systemctl restart nfs-kernel-server
  $SUDO exportfs -ra
  $SUDO mount -t nfs -o vers=4.2 "127.0.0.1:$export_dir" "$root/nfs"
  mounts+=("$root/nfs")
  nfs=1
fi

grep "$root" /proc/self/mountinfo

tests="FullyQualifiedName~LiteDB.Tests.Engine.RealStorageAdmission_Tests"
native="$tests.Local_storage_gets_native_admission_across_processes"
refused="$tests.Network_and_virtual_storage_is_refused_unless_opted_in"
probe="$tests.The_enforcement_probe_detects_storage_that_grants_a_conflicting_lock"

failed=0
session() { # name dir expect locks filter
  local name=$1 dir=$2 fs
  fs=$(findmnt -n -o FSTYPE --mountpoint "$dir" | tail -n 1)
  echo "::group::$name ($fs, expect $3${4:+, locks $4})"
  LITEDB_STORAGE_DIR="$dir" LITEDB_STORAGE_EXPECT="$3" LITEDB_STORAGE_FS="$fs" LITEDB_STORAGE_LOCKS="$4" \
    dotnet test LiteDB.Tests/LiteDB.Tests.csproj --configuration Release --framework net8.0 --no-build \
      /p:TestingEnabled=true --settings tests.runsettings --logger "trx;LogFileName=$name.trx" \
      --results-directory "$out" --filter "$5" || failed=1
  echo "::endgroup::"
  if python3 .github/scripts/check_trx_executed.py "$out/$name.trx" "Storage matrix $name"; then
    summary "| $name | $fs | $3 | passed |"
  else
    summary "| $name | $fs | $3 | FAILED |"
    failed=1
  fi
}

session exfat "$root/exfat" native "" "$native"
session vfat "$root/vfat" native "" "$native"
session ntfs-3g "$root/ntfs-3g" native "" "$native"
session bindfs "$root/bindfs" virtual enforced "$refused|$probe"
session bindfs-lock-forwarding "$root/bindfs-forward" virtual ignored "$refused|$probe"
[ -z "$nfs" ] || session nfs "$root/nfs" network "" "$refused"
exit $failed
