#!/usr/bin/env bash
# docs/storage-support.md: a local exFAT volume (MNT_LOCAL) gets native admission on macOS:
# a second writable process is refused and read-only processes coexist (D-24).
set -euo pipefail
out="$PWD/artifacts/storage-matrix"
mkdir -p "$out"
root=$(mktemp -d /tmp/litedb-storage.XXXXXX)
hdiutil create -size 64m -fs ExFAT -volname LiteDBExFAT "$root/exfat.dmg" >/dev/null
volume=$(hdiutil attach -nobrowse "$root/exfat.dmg" | grep -o '/Volumes/.*' | sed 's/[[:space:]]*$//' | tail -1)
trap 'hdiutil detach "$volume" -force >/dev/null || true' EXIT
fs=$(mount | awk -v v="$volume" '$3 == v { sub(/^\(/, "", $4); sub(/,$/, "", $4); print $4 }')
echo "exFAT image at $volume ($fs)"
failed=0
LITEDB_STORAGE_DIR="$volume" LITEDB_STORAGE_EXPECT=native LITEDB_STORAGE_FS="$fs" \
  dotnet test LiteDB.Tests/LiteDB.Tests.csproj --configuration Release --framework net8.0 --no-build \
    /p:TestingEnabled=true --settings tests.runsettings --logger "trx;LogFileName=exfat.trx" --results-directory "$out" \
    --filter "FullyQualifiedName~LiteDB.Tests.Engine.RealStorageAdmission_Tests.Local_storage_gets_native_admission_across_processes" || failed=1
python3 .github/scripts/check_trx_executed.py "$out/exfat.trx" "Storage matrix macOS exFAT" || failed=1
result=passed; [ "$failed" = 0 ] || result=FAILED
printf '### Storage matrix (macOS)\n\n| Session | File system | Expect | Result |\n| --- | --- | --- | --- |\n| exfat | %s | native | %s |\n' "$fs" "$result" >> "${GITHUB_STEP_SUMMARY:-/dev/null}"
exit $failed
