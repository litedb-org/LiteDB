#!/usr/bin/env bash
# docs/storage-support.md: local exFAT and FAT (msdos) volumes (MNT_LOCAL) get native admission on macOS, per
# directory (D-33, one writer per folder): a second writing process is refused, for the same and for another
# database of the folder, and read-only processes coexist (D-24). Every name of an open database (another Unicode
# normalization, another case, a new name after a rename, from a process with invariant globalization) is refused
# next to a writer, two processes creating databases in one folder admit one, and a rebuild keeps other processes
# out (MacFatAdmission_Tests).
set -euo pipefail
out="$PWD/artifacts/storage-matrix"
mkdir -p "$out"
root=$(mktemp -d /tmp/litedb-storage.XXXXXX)
volumes=()
trap 'for v in "${volumes[@]}"; do hdiutil detach "$v" -force >/dev/null || true; done' EXIT
failed=0
rows=""
session() {
  local name=$1 format=$2 label=$3
  hdiutil create -size 64m -fs "$format" -volname "$label" "$root/$name.dmg" >/dev/null
  local volume
  volume=$(hdiutil attach -nobrowse "$root/$name.dmg" | grep -o '/Volumes/.*' | sed 's/[[:space:]]*$//' | tail -1)
  volumes+=("$volume")
  local fs
  fs=$(mount | awk -v v="$volume" '$3 == v { sub(/^\(/, "", $4); sub(/,$/, "", $4); print $4 }')
  echo "$format image at $volume ($fs)"
  local result=passed
  LITEDB_STORAGE_DIR="$volume" LITEDB_STORAGE_EXPECT=native LITEDB_STORAGE_FS="$fs" \
    dotnet test LiteDB.Tests/LiteDB.Tests.csproj --configuration Release --framework net8.0 --no-build \
      /p:TestingEnabled=true --settings tests.runsettings --logger "trx;LogFileName=$name.trx" --results-directory "$out" \
      --filter "FullyQualifiedName~LiteDB.Tests.Engine.RealStorageAdmission_Tests.Local_storage_gets_native_admission_across_processes|FullyQualifiedName~LiteDB.Tests.Engine.MacFatAdmission_Tests" \
    || result=FAILED
  python3 .github/scripts/check_trx_executed.py "$out/$name.trx" "Storage matrix macOS $name" || result=FAILED
  [ "$result" = passed ] || failed=1
  rows+="| $name | $fs | native | $result |"$'\n'
}
session exfat ExFAT LiteDBExFAT
session msdos "MS-DOS FAT32" LITEDBFAT
printf '### Storage matrix (macOS)\n\n| Session | File system | Expect | Result |\n| --- | --- | --- | --- |\n%s' "$rows" >> "${GITHUB_STEP_SUMMARY:-/dev/null}"
exit $failed
