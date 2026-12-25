# docs/storage-support.md: a database on an SMB share (\\localhost\<share>) is network storage
# (DRIVE_REMOTE). Direct refuses it by default and opens it with Admission=unsafe-shared-storage.
$ErrorActionPreference = 'Stop'
$out = Join-Path $PWD 'artifacts/storage-matrix'
New-Item -ItemType Directory -Force -Path $out | Out-Null
$local = Join-Path $env:RUNNER_TEMP 'litedb-smb'
New-Item -ItemType Directory -Force -Path $local | Out-Null
$share = 'litedb-storage'
New-SmbShare -Name $share -Path $local -FullAccess 'Everyone' | Out-Null
try {
    $unc = "\\localhost\$share"
    $fs = (Get-Volume -DriveLetter (Get-Item $local).PSDrive.Name).FileSystem
    Write-Host "SMB share $unc over $local ($fs)"
    $env:LITEDB_STORAGE_DIR = $unc
    $env:LITEDB_STORAGE_EXPECT = 'network'
    $env:LITEDB_STORAGE_FS = $fs
    $filter = 'FullyQualifiedName~LiteDB.Tests.Engine.RealStorageAdmission_Tests.Network_and_virtual_storage_is_refused_unless_opted_in'
    dotnet test LiteDB.Tests/LiteDB.Tests.csproj --configuration Release --framework net8.0 --no-build `
        /p:TestingEnabled=true --settings tests.runsettings --logger 'trx;LogFileName=smb.trx' `
        --results-directory $out --filter $filter
    $failed = $LASTEXITCODE -ne 0
    python .github/scripts/check_trx_executed.py (Join-Path $out 'smb.trx') 'Storage matrix SMB'
    $failed = $failed -or $LASTEXITCODE -ne 0
    $result = if ($failed) { 'FAILED' } else { 'passed' }
    if ($env:GITHUB_STEP_SUMMARY) {
        Add-Content $env:GITHUB_STEP_SUMMARY "### Storage matrix (Windows)`n`n| Session | File system | Expect | Result |`n| --- | --- | --- | --- |`n| smb ($unc) | $fs | network | $result |"
    }
    if ($failed) { exit 1 }
}
finally {
    Remove-SmbShare -Name $share -Force
}
