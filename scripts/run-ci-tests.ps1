param(
    [Parameter(Mandatory = $true)][int]$RuntimeMajor,
    [Parameter(Mandatory = $true)][string]$Framework,
    [ValidateSet('x64', 'x86', 'arm64')][string]$Architecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant(),
    [string]$Filter,
    [string]$ResultFile = 'TestResults.trx',
    [string]$RuntimeDirectory,
    [switch]$PartitionSuite,
    [string]$VerifyPartitions,
    [string]$DiscoveryFile,
    # 'i/n': run only shard i of the partitions (all are still verified and declared).
    [ValidatePattern('^$|^[1-9][0-9]*/[1-9][0-9]*$')][string]$PartitionShard,
    [ValidateRange(1, 299)][int]$HangTimeoutSeconds = 240
)

$ErrorActionPreference = 'Stop'
if ($IsLinux -and !$env:LITEDB_CI_TMPDIR) {
    # Keep the original temp volume, with a private base shared by parent and children.
    $privateTmp = Join-Path ([IO.Path]::GetTempPath()) ("litedb-ci-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory $privateTmp | Out-Null
    & chmod 700 -- $privateTmp
    if ($LASTEXITCODE -ne 0) { throw 'Could not make the Linux test temp directory private.' }
    $env:TMPDIR = $privateTmp
    $env:LITEDB_CI_TMPDIR = $privateTmp
}
$repoRoot = Split-Path $PSScriptRoot -Parent
$temporary = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [IO.Path]::GetTempPath() }
if (!$RuntimeDirectory) {
    . (Join-Path $PSScriptRoot 'download-retry.ps1')
    $RuntimeDirectory = Join-Path $temporary "litedb-runtime-$RuntimeMajor-$Architecture"
    # Explicit versions bypass aka.ms, which can point at an unavailable release.
    $metadataUrl = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/$RuntimeMajor.0/releases.json"
    $metadataFile = Join-Path $temporary "litedb-dotnet-releases-$RuntimeMajor.json"
    try {
        Save-Download $metadataUrl $metadataFile
        $metadata = Get-Content $metadataFile -Raw | ConvertFrom-Json
    } catch {
        throw "Could not fetch .NET $RuntimeMajor runtime release metadata from ${metadataUrl}: $($_.Exception.Message)"
    }
    $runtimeVersion = $metadata.'latest-runtime'
    if ($runtimeVersion -notmatch "^$RuntimeMajor\.0\.\d+$") {
        throw "Invalid latest-runtime '$runtimeVersion' in .NET $RuntimeMajor release metadata from $metadataUrl."
    }
    Write-Host "Installing .NET runtime $runtimeVersion ($Architecture)."
    if ($IsWindows) {
        $installer = Join-Path $temporary 'litedb-dotnet-install.ps1'
        Save-Download 'https://dot.net/v1/dotnet-install.ps1' $installer
        & $installer -Runtime dotnet -Version $runtimeVersion -Architecture $Architecture -InstallDir $RuntimeDirectory -NoPath
    } else {
        $installer = Join-Path $temporary 'litedb-dotnet-install.sh'
        Save-Download 'https://dot.net/v1/dotnet-install.sh' $installer
        & bash $installer --runtime dotnet --version $runtimeVersion --architecture $Architecture --install-dir $RuntimeDirectory --no-path
        if ($LASTEXITCODE -ne 0) { throw 'Runtime installation failed.' }
    }
}
$hostName = if ($IsWindows) { 'dotnet.exe' } else { 'dotnet' }
$testHost = Join-Path $RuntimeDirectory $hostName
if (!(Test-Path $testHost)) { throw "Test runtime host not found: $testHost" }
& $testHost --info
if ($LASTEXITCODE -ne 0) { throw 'Test runtime host could not start.' }

# Run disjoint slices in separate test sessions, each still limited to 300 seconds.
# The final complement includes new namespaces automatically. Every slice also runs
# the runtime/architecture and hook guards below; no tests are sampled or skipped.
# Each partition is a conjunction of FullyQualifiedName contains (~) / not-contains (!~)
# clauses. A clause can contain OR alternatives (|), so the coverage check below
# can evaluate the filters exactly as VSTest does.
if ($PartitionShard -and !$PartitionSuite) { throw 'PartitionShard requires PartitionSuite.' }
if ($PartitionSuite) {
    if ($Filter) { throw 'PartitionSuite cannot be combined with Filter.' }
    $groups = [ordered]@{
        # Windows x64 .NET 10 aborted issues at the 300 s limit with no failure, and
        # remaining-regressions took 229 s there (docs/ci-partition-capacity.md). Each slice is
        # the old filter AND a list of class prefixes; the complement is the rest.
        issues = 'FullyQualifiedName~LiteDB.Tests.Issues.&FullyQualifiedName!~LiteDB.Tests.Issues.Issue2803&FullyQualifiedName!~LiteDB.Tests.Issues.Issue3047&FullyQualifiedName!~LiteDB.Tests.Issues.Issue3208&FullyQualifiedName!~LiteDB.Tests.Issues.Issue3289&FullyQualifiedName!~LiteDB.Tests.Issues.Issue2953&FullyQualifiedName!~LiteDB.Tests.Issues.Issue2854'
        'issues-errors' = 'FullyQualifiedName~LiteDB.Tests.Issues.&(FullyQualifiedName~LiteDB.Tests.Issues.Issue2803|FullyQualifiedName~LiteDB.Tests.Issues.Issue3047)'
        'issues-commit' = 'FullyQualifiedName~LiteDB.Tests.Issues.&(FullyQualifiedName~LiteDB.Tests.Issues.Issue3208|FullyQualifiedName~LiteDB.Tests.Issues.Issue3289)'
        # Damaged 5.x files: about as long as all other issue tests together.
        'issues-damage-rebuild' = '(FullyQualifiedName~LiteDB.Tests.Issues.Issue2953|FullyQualifiedName~LiteDB.Tests.Issues.Issue2854)&(FullyQualifiedName~LiteDB.Tests.Issues.Issue2953_Rebuild|FullyQualifiedName~LiteDB.Tests.Issues.Issue2953_Reports)'
        'issues-damage' = '(FullyQualifiedName~LiteDB.Tests.Issues.Issue2953|FullyQualifiedName~LiteDB.Tests.Issues.Issue2854)&FullyQualifiedName!~LiteDB.Tests.Issues.Issue2953_Rebuild&FullyQualifiedName!~LiteDB.Tests.Issues.Issue2953_Reports'
        rebuild = 'FullyQualifiedName~LiteDB.Tests.Engine.Rebuild'
        'engine-compact' = 'FullyQualifiedName~LiteDB.Tests.Engine.Compact'
        'engine-index' = 'FullyQualifiedName~LiteDB.Tests.Engine.Index'
        # Windows x86 TRX timings: separate shared coordination and allocation work
        # from the engine complement (docs/ci-partition-capacity.md).
        # Windows x64 .NET 10 aborted engine-shared at the 300 s limit after 554 of 595
        # cases (docs/ci-partition-capacity.md). Each slice is the old filter AND one list
        # of class prefixes; the complement is the old filter AND NOT every prefix, so
        # together they select exactly the old engine-shared set, new classes included.
        'engine-shared-writer' = 'FullyQualifiedName~LiteDB.Tests.Engine.&FullyQualifiedName~Shared&FullyQualifiedName!~LiteDB.Tests.Engine.Rebuild&FullyQualifiedName!~LiteDB.Tests.Engine.Compact&FullyQualifiedName!~LiteDB.Tests.Engine.Index&FullyQualifiedName!~LiteDB.Tests.Engine.Allocation&(FullyQualifiedName~LiteDB.Tests.Engine.SharedConcurrentOpen_Tests|FullyQualifiedName~LiteDB.Tests.Engine.SharedWriterPressure_Tests|FullyQualifiedName~LiteDB.Tests.Engine.SharedCheckpointRationing_Tests|FullyQualifiedName~LiteDB.Tests.Engine.SharedWriterWatchdog_Tests|FullyQualifiedName~LiteDB.Tests.Engine.SharedRetryWriterRelease_Tests|FullyQualifiedName~LiteDB.Tests.Engine.SharedOrdinaryOpen_Tests|FullyQualifiedName~LiteDB.Tests.Engine.SharedWriterIntent_Tests|FullyQualifiedName~LiteDB.Tests.Engine.SharedLazyCheckpoint_Tests)'
        'engine-shared-teardown' = 'FullyQualifiedName~LiteDB.Tests.Engine.&FullyQualifiedName~Shared&FullyQualifiedName!~LiteDB.Tests.Engine.Rebuild&FullyQualifiedName!~LiteDB.Tests.Engine.Compact&FullyQualifiedName!~LiteDB.Tests.Engine.Index&FullyQualifiedName!~LiteDB.Tests.Engine.Allocation&(FullyQualifiedName~LiteDB.Tests.Engine.SharedSelfCloseCallback_Tests|FullyQualifiedName~LiteDB.Tests.Engine.SharedTeardownOverlap_Tests|FullyQualifiedName~LiteDB.Tests.Engine.SharedAbandonedReader_Tests|FullyQualifiedName~LiteDB.Tests.Engine.SharedReaderModel_Tests|FullyQualifiedName~LiteDB.Tests.Engine.SharedTransactionEndRace_Tests|FullyQualifiedName~LiteDB.Tests.Engine.SharedReaderCleanupCycles_Tests|FullyQualifiedName~LiteDB.Tests.Engine.SharedPeerCallback_Tests|FullyQualifiedName~LiteDB.Tests.Engine.SharedPeerReaderCallback_Tests|FullyQualifiedName~LiteDB.Tests.Engine.SharedPeerCloseCallback_Tests)'
        'engine-shared' = 'FullyQualifiedName~LiteDB.Tests.Engine.&FullyQualifiedName~Shared&FullyQualifiedName!~LiteDB.Tests.Engine.Rebuild&FullyQualifiedName!~LiteDB.Tests.Engine.Compact&FullyQualifiedName!~LiteDB.Tests.Engine.Index&FullyQualifiedName!~LiteDB.Tests.Engine.Allocation&FullyQualifiedName!~LiteDB.Tests.Engine.SharedConcurrentOpen_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.SharedWriterPressure_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.SharedCheckpointRationing_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.SharedWriterWatchdog_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.SharedRetryWriterRelease_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.SharedOrdinaryOpen_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.SharedWriterIntent_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.SharedLazyCheckpoint_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.SharedSelfCloseCallback_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.SharedTeardownOverlap_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.SharedAbandonedReader_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.SharedReaderModel_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.SharedTransactionEndRace_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.SharedReaderCleanupCycles_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.SharedPeerCallback_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.SharedPeerReaderCallback_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.SharedPeerCloseCallback_Tests'
        # Keep the observed x86 allocation stall below the 180-second capacity
        # target by isolating WAL failures and the three other heavy classes.
        'engine-allocation-wal' = 'FullyQualifiedName~LiteDB.Tests.Engine.AllocationWalFailure_Tests'
        'engine-allocation-stress' = 'FullyQualifiedName~LiteDB.Tests.Engine.AllocationConcurrent_Tests|FullyQualifiedName~LiteDB.Tests.Engine.AllocationPowerLoss_Tests|FullyQualifiedName~LiteDB.Tests.Engine.AllocationOracle_Tests'
        # This complement intentionally catches future Allocation test classes.
        'engine-allocation' = 'FullyQualifiedName~LiteDB.Tests.Engine.Allocation&FullyQualifiedName!~LiteDB.Tests.Engine.AllocationWalFailure_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.AllocationConcurrent_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.AllocationPowerLoss_Tests&FullyQualifiedName!~LiteDB.Tests.Engine.AllocationOracle_Tests'
        # Windows x86 .NET 8 aborted the engine session at the 300 s limit after 430 of 596
        # cases on phase 4 (docs/ci-partition-capacity.md). Each slice is the old engine
        # filter AND one list of class prefixes; the complement is the old filter AND NOT
        # every prefix, so together they select exactly the old engine set.
        'engine-primary-key-delete-fault' = 'FullyQualifiedName~LiteDB.Tests.Engine.&FullyQualifiedName!~LiteDB.Tests.Engine.Rebuild&FullyQualifiedName!~LiteDB.Tests.Engine.Compact&FullyQualifiedName!~LiteDB.Tests.Engine.Index&FullyQualifiedName!~Shared&FullyQualifiedName!~LiteDB.Tests.Engine.Allocation&FullyQualifiedName~LiteDB.Tests.Engine.PrimaryKeyDeleteFault'
        'engine-primary-key-delete' = 'FullyQualifiedName~LiteDB.Tests.Engine.&FullyQualifiedName!~LiteDB.Tests.Engine.Rebuild&FullyQualifiedName!~LiteDB.Tests.Engine.Compact&FullyQualifiedName!~LiteDB.Tests.Engine.Index&FullyQualifiedName!~Shared&FullyQualifiedName!~LiteDB.Tests.Engine.Allocation&FullyQualifiedName~LiteDB.Tests.Engine.PrimaryKeyDelete&FullyQualifiedName!~LiteDB.Tests.Engine.PrimaryKeyDeleteFault'
        'engine-handles-coordinator' = 'FullyQualifiedName~LiteDB.Tests.Engine.&FullyQualifiedName!~LiteDB.Tests.Engine.Rebuild&FullyQualifiedName!~LiteDB.Tests.Engine.Compact&FullyQualifiedName!~LiteDB.Tests.Engine.Index&FullyQualifiedName!~Shared&FullyQualifiedName!~LiteDB.Tests.Engine.Allocation&(FullyQualifiedName~LiteDB.Tests.Engine.TransactionHandle|FullyQualifiedName~LiteDB.Tests.Engine.Coordinator)'
        'engine-migration' = 'FullyQualifiedName~LiteDB.Tests.Engine.&FullyQualifiedName!~LiteDB.Tests.Engine.Rebuild&FullyQualifiedName!~LiteDB.Tests.Engine.Compact&FullyQualifiedName!~LiteDB.Tests.Engine.Index&FullyQualifiedName!~Shared&FullyQualifiedName!~LiteDB.Tests.Engine.Allocation&FullyQualifiedName~LiteDB.Tests.Engine.ComputedIndex'
        'engine-dates' = 'FullyQualifiedName~LiteDB.Tests.Engine.&FullyQualifiedName!~LiteDB.Tests.Engine.Rebuild&FullyQualifiedName!~LiteDB.Tests.Engine.Compact&FullyQualifiedName!~LiteDB.Tests.Engine.Index&FullyQualifiedName!~Shared&FullyQualifiedName!~LiteDB.Tests.Engine.Allocation&FullyQualifiedName~LiteDB.Tests.Engine.RepeatedLocalHour'
        # Windows x86 needed 287 of the 300 seconds for engine (docs/ci-partition-capacity.md).
        'engine-files' = 'FullyQualifiedName~LiteDB.Tests.Engine.&FullyQualifiedName!~LiteDB.Tests.Engine.Rebuild&FullyQualifiedName!~LiteDB.Tests.Engine.Compact&FullyQualifiedName!~LiteDB.Tests.Engine.Index&FullyQualifiedName!~Shared&FullyQualifiedName!~LiteDB.Tests.Engine.Allocation&FullyQualifiedName!~LiteDB.Tests.Engine.PrimaryKeyDelete&FullyQualifiedName!~LiteDB.Tests.Engine.TransactionHandle&FullyQualifiedName!~LiteDB.Tests.Engine.Coordinator&FullyQualifiedName!~LiteDB.Tests.Engine.ComputedIndex&FullyQualifiedName!~LiteDB.Tests.Engine.RepeatedLocalHour&(FullyQualifiedName~LiteDB.Tests.Engine.StreamFullDisk|FullyQualifiedName~LiteDB.Tests.Engine.LegacyConversionOpenReader|FullyQualifiedName~LiteDB.Tests.Engine.TimeoutAfterWalRestore)'
        engine = 'FullyQualifiedName~LiteDB.Tests.Engine.&FullyQualifiedName!~LiteDB.Tests.Engine.Rebuild&FullyQualifiedName!~LiteDB.Tests.Engine.Compact&FullyQualifiedName!~LiteDB.Tests.Engine.Index&FullyQualifiedName!~Shared&FullyQualifiedName!~LiteDB.Tests.Engine.Allocation&FullyQualifiedName!~LiteDB.Tests.Engine.PrimaryKeyDelete&FullyQualifiedName!~LiteDB.Tests.Engine.TransactionHandle&FullyQualifiedName!~LiteDB.Tests.Engine.Coordinator&FullyQualifiedName!~LiteDB.Tests.Engine.ComputedIndex&FullyQualifiedName!~LiteDB.Tests.Engine.RepeatedLocalHour&FullyQualifiedName!~LiteDB.Tests.Engine.StreamFullDisk&FullyQualifiedName!~LiteDB.Tests.Engine.LegacyConversionOpenReader&FullyQualifiedName!~LiteDB.Tests.Engine.TimeoutAfterWalRestore'
        'query-not-equal' = 'FullyQualifiedName~LiteDB.Tests.QueryTest.NotEqualIndex_Tests'
        # Keep deterministic 5k/20k qualification out of the general query session.
        # The four cases still run on every complete-suite leg, with the same timeout.
        'vector-mutation-counts' = 'FullyQualifiedName~LiteDB.Tests.QueryTest.VectorIndex_Tests.Seeded_ordinary_mutations_count_deferral_without_timing'
        # Windows x86 query sessions reached 176-254 s of the 300 s limit and aborted once
        # (docs/ci-partition-capacity.md). The vector and range slices are the old query
        # filter AND a prefix list; the complement is the old filter AND NOT those prefixes.
        'query-vector-stress' = 'FullyQualifiedName~LiteDB.Tests.QueryTest.&FullyQualifiedName!~LiteDB.Tests.QueryTest.NotEqualIndex_Tests&FullyQualifiedName!~LiteDB.Tests.QueryTest.VectorIndex_Tests.Seeded_ordinary_mutations_count_deferral_without_timing&(FullyQualifiedName~LiteDB.Tests.QueryTest.VectorIndex_Tests.Review2_|FullyQualifiedName~LiteDB.Tests.QueryTest.VectorIndex_Tests.Fuzz_sized_)'
        'query-vector' = 'FullyQualifiedName~LiteDB.Tests.QueryTest.&FullyQualifiedName!~LiteDB.Tests.QueryTest.NotEqualIndex_Tests&FullyQualifiedName!~LiteDB.Tests.QueryTest.VectorIndex_Tests.Seeded_ordinary_mutations_count_deferral_without_timing&FullyQualifiedName~LiteDB.Tests.QueryTest.VectorIndex_Tests&FullyQualifiedName!~LiteDB.Tests.QueryTest.VectorIndex_Tests.Review2_&FullyQualifiedName!~LiteDB.Tests.QueryTest.VectorIndex_Tests.Fuzz_sized_'
        'query-range' = 'FullyQualifiedName~LiteDB.Tests.QueryTest.&FullyQualifiedName!~LiteDB.Tests.QueryTest.NotEqualIndex_Tests&FullyQualifiedName!~LiteDB.Tests.QueryTest.VectorIndex_Tests.Seeded_ordinary_mutations_count_deferral_without_timing&(FullyQualifiedName~LiteDB.Tests.QueryTest.RangeUnion|FullyQualifiedName~LiteDB.Tests.QueryTest.BooleanRange|FullyQualifiedName~LiteDB.Tests.QueryTest.ExactNumericScanParity)'
        query = 'FullyQualifiedName~LiteDB.Tests.QueryTest.&FullyQualifiedName!~LiteDB.Tests.QueryTest.NotEqualIndex_Tests&FullyQualifiedName!~LiteDB.Tests.QueryTest.VectorIndex_Tests.Seeded_ordinary_mutations_count_deferral_without_timing&FullyQualifiedName!~LiteDB.Tests.QueryTest.VectorIndex_Tests&FullyQualifiedName!~LiteDB.Tests.QueryTest.RangeUnion&FullyQualifiedName!~LiteDB.Tests.QueryTest.BooleanRange&FullyQualifiedName!~LiteDB.Tests.QueryTest.ExactNumericScanParity'
        # Mapped storage and coordination upgrades dominate shared-process timings.
        'shared-mapped-process' = 'FullyQualifiedName~LiteDB.Internals.SharedMappedProcess'
        'shared-upgrade-process' = 'FullyQualifiedName~LiteDB.Internals.SharedCoordinationUpgradeProcess'
        # macOS Intel .NET 9/10 aborted shared-process at the 300 s limit with no failure
        # (Full CI 49284012063; docs/ci-partition-capacity.md). Each slice is the old
        # shared-process filter AND one list of class prefixes; the complement is the old
        # filter AND NOT every prefix, so together they select exactly the old set.
        'shared-process-truncate' = 'FullyQualifiedName~LiteDB.Internals.Shared&FullyQualifiedName~Process&FullyQualifiedName!~LiteDB.Internals.SharedMappedProcess&FullyQualifiedName!~LiteDB.Internals.SharedCoordinationUpgradeProcess&(FullyQualifiedName~LiteDB.Internals.SharedOneFileTruncate)'
        'shared-process-storage' = 'FullyQualifiedName~LiteDB.Internals.Shared&FullyQualifiedName~Process&FullyQualifiedName!~LiteDB.Internals.SharedMappedProcess&FullyQualifiedName!~LiteDB.Internals.SharedCoordinationUpgradeProcess&(FullyQualifiedName~LiteDB.Internals.SharedStorageProcess|FullyQualifiedName~LiteDB.Internals.SharedSlotGenerations|FullyQualifiedName~LiteDB.Internals.SharedOneFileLegacyConversionProcess)'
        'shared-process-linger-tenure' = 'FullyQualifiedName~LiteDB.Internals.Shared&FullyQualifiedName~Process&FullyQualifiedName!~LiteDB.Internals.SharedMappedProcess&FullyQualifiedName!~LiteDB.Internals.SharedCoordinationUpgradeProcess&(FullyQualifiedName~LiteDB.Internals.SharedLinger|FullyQualifiedName~LiteDB.Internals.SharedWriterTenure|FullyQualifiedName~LiteDB.Internals.SharedOneFileBootstrap)'
        'shared-process' = 'FullyQualifiedName~LiteDB.Internals.Shared&FullyQualifiedName~Process&FullyQualifiedName!~LiteDB.Internals.SharedMappedProcess&FullyQualifiedName!~LiteDB.Internals.SharedCoordinationUpgradeProcess&FullyQualifiedName!~LiteDB.Internals.SharedOneFileTruncate&FullyQualifiedName!~LiteDB.Internals.SharedStorageProcess&FullyQualifiedName!~LiteDB.Internals.SharedSlotGenerations&FullyQualifiedName!~LiteDB.Internals.SharedOneFileLegacyConversionProcess&FullyQualifiedName!~LiteDB.Internals.SharedLinger&FullyQualifiedName!~LiteDB.Internals.SharedWriterTenure&FullyQualifiedName!~LiteDB.Internals.SharedOneFileBootstrap'
        # The old shared session exhausted 300 s while still completing cases.
        # Keep process-death matrices and tenure reviews independently bounded.
        'shared-maintenance-crash-death' = 'FullyQualifiedName~LiteDB.Internals.SharedOneFileMaintenanceCrash&FullyQualifiedName!~Process&FullyQualifiedName~Every_maintenance_death_preserves_committed_pair_and_repeats'
        'shared-maintenance-crash-recovery' = 'FullyQualifiedName~LiteDB.Internals.SharedOneFileMaintenanceCrash&FullyQualifiedName!~Process&FullyQualifiedName~Recovery_can_itself_die_and_be_repeated'
        # Complement retains rollback and any future theories; no cases disappear.
        'shared-maintenance-crash' = 'FullyQualifiedName~LiteDB.Internals.SharedOneFileMaintenanceCrash&FullyQualifiedName!~Process&FullyQualifiedName!~Every_maintenance_death_preserves_committed_pair_and_repeats&FullyQualifiedName!~Recovery_can_itself_die_and_be_repeated'
        'shared-final-close' = 'FullyQualifiedName~LiteDB.Internals.SharedOneFileFinalClose&FullyQualifiedName!~Process'
        'shared-rebuild' = 'FullyQualifiedName~LiteDB.Internals.SharedOneFileRebuild&FullyQualifiedName!~Process'
        'shared-writer-tenure' = 'FullyQualifiedName~LiteDB.Internals.SharedWriterTenure&FullyQualifiedName!~Process'
        # Shared linger classes (about 60 s on Windows x64) took 'shared' past 300 s.
        'shared-linger' = 'FullyQualifiedName~LiteDB.Internals.SharedLinger&FullyQualifiedName!~Process'
        # Windows x64 completed only 615-622 of 640 shared cases before the 300 s abort
        # (docs/ci-partition-capacity.md). Each slice is the old shared filter AND one
        # list of class prefixes; the complement is the old filter AND NOT every prefix,
        # so together they select exactly the old shared set, new classes included.
        'shared-reuse-recovery' = 'FullyQualifiedName~LiteDB.Internals.Shared&FullyQualifiedName!~Process&FullyQualifiedName!~LiteDB.Internals.SharedOneFileMaintenanceCrash&FullyQualifiedName!~LiteDB.Internals.SharedOneFileFinalClose&FullyQualifiedName!~LiteDB.Internals.SharedOneFileRebuild&FullyQualifiedName!~LiteDB.Internals.SharedWriterTenure&FullyQualifiedName!~LiteDB.Internals.SharedLinger&(FullyQualifiedName~LiteDB.Internals.SharedOneFileProductionReuse|FullyQualifiedName~LiteDB.Internals.SharedOneFileReuse|FullyQualifiedName~LiteDB.Internals.SharedOneFileRecoveryCuts|FullyQualifiedName~LiteDB.Internals.SharedOneFileConversionPowerLoss|FullyQualifiedName~LiteDB.Internals.SharedOneFileReplacementReplay|FullyQualifiedName~LiteDB.Internals.SharedOneFileEnvelopeCut)'
        'shared-warm-readers' = 'FullyQualifiedName~LiteDB.Internals.Shared&FullyQualifiedName!~Process&FullyQualifiedName!~LiteDB.Internals.SharedOneFileMaintenanceCrash&FullyQualifiedName!~LiteDB.Internals.SharedOneFileFinalClose&FullyQualifiedName!~LiteDB.Internals.SharedOneFileRebuild&FullyQualifiedName!~LiteDB.Internals.SharedWriterTenure&FullyQualifiedName!~LiteDB.Internals.SharedLinger&(FullyQualifiedName~LiteDB.Internals.SharedOneFileWarm|FullyQualifiedName~LiteDB.Internals.SharedOneFileAbandoned|FullyQualifiedName~LiteDB.Internals.SharedOneFileTenureAbandonedReader|FullyQualifiedName~LiteDB.Internals.SharedReaderCleanup)'
        'shared-truncate-dispose' = 'FullyQualifiedName~LiteDB.Internals.Shared&FullyQualifiedName!~Process&FullyQualifiedName!~LiteDB.Internals.SharedOneFileMaintenanceCrash&FullyQualifiedName!~LiteDB.Internals.SharedOneFileFinalClose&FullyQualifiedName!~LiteDB.Internals.SharedOneFileRebuild&FullyQualifiedName!~LiteDB.Internals.SharedWriterTenure&FullyQualifiedName!~LiteDB.Internals.SharedLinger&(FullyQualifiedName~LiteDB.Internals.SharedOneFileTruncate|FullyQualifiedName~LiteDB.Internals.SharedOneFileWalHeld|FullyQualifiedName~LiteDB.Internals.SharedOneFileEmptyLog|FullyQualifiedName~LiteDB.Internals.SharedOneFileDisposeCompletion|FullyQualifiedName~LiteDB.Internals.SharedDisposeCompletion|FullyQualifiedName~LiteDB.Internals.SharedOneFileMaintenance)'
        shared = 'FullyQualifiedName~LiteDB.Internals.Shared&FullyQualifiedName!~Process&FullyQualifiedName!~LiteDB.Internals.SharedOneFileMaintenanceCrash&FullyQualifiedName!~LiteDB.Internals.SharedOneFileFinalClose&FullyQualifiedName!~LiteDB.Internals.SharedOneFileRebuild&FullyQualifiedName!~LiteDB.Internals.SharedWriterTenure&FullyQualifiedName!~LiteDB.Internals.SharedLinger&FullyQualifiedName!~LiteDB.Internals.SharedOneFileProductionReuse&FullyQualifiedName!~LiteDB.Internals.SharedOneFileReuse&FullyQualifiedName!~LiteDB.Internals.SharedOneFileRecoveryCuts&FullyQualifiedName!~LiteDB.Internals.SharedOneFileConversionPowerLoss&FullyQualifiedName!~LiteDB.Internals.SharedOneFileReplacementReplay&FullyQualifiedName!~LiteDB.Internals.SharedOneFileEnvelopeCut&FullyQualifiedName!~LiteDB.Internals.SharedOneFileWarm&FullyQualifiedName!~LiteDB.Internals.SharedOneFileAbandoned&FullyQualifiedName!~LiteDB.Internals.SharedOneFileTenureAbandonedReader&FullyQualifiedName!~LiteDB.Internals.SharedReaderCleanup&FullyQualifiedName!~LiteDB.Internals.SharedOneFileTruncate&FullyQualifiedName!~LiteDB.Internals.SharedOneFileWalHeld&FullyQualifiedName!~LiteDB.Internals.SharedOneFileEmptyLog&FullyQualifiedName!~LiteDB.Internals.SharedOneFileDisposeCompletion&FullyQualifiedName!~LiteDB.Internals.SharedDisposeCompletion&FullyQualifiedName!~LiteDB.Internals.SharedOneFileMaintenance'
        # Windows x86 aborted mvcc and internals at the 300 s limit with no failure
        # (docs/ci-partition-capacity.md). Each slice is the old filter AND a class or
        # method prefix (mvcc-killed-reclaimer names one theory, whose name already
        # contains LiteDB.Internals.Mvcc); each complement keeps the old filter AND NOT
        # those prefixes.
        'mvcc-killed-reclaimer' = 'FullyQualifiedName~LiteDB.Internals.MvccReclamationProcess_Tests.KilledReclaimerCannotInvalidateLiveReaderOrReusedSlotRecovery'
        'mvcc-process' = 'FullyQualifiedName~LiteDB.Internals.Mvcc&(FullyQualifiedName~LiteDB.Internals.MvccReclamationProcess_Tests.|FullyQualifiedName~LiteDB.Internals.MvccSharedProcess_Tests.)&FullyQualifiedName!~LiteDB.Internals.MvccReclamationProcess_Tests.KilledReclaimerCannotInvalidateLiveReaderOrReusedSlotRecovery'
        mvcc = 'FullyQualifiedName~LiteDB.Internals.Mvcc&FullyQualifiedName!~LiteDB.Internals.MvccReclamationProcess_Tests.&FullyQualifiedName!~LiteDB.Internals.MvccSharedProcess_Tests.'
        # macOS Intel .NET 9 aborted internals at the 300 s limit with no failure (same run).
        # Slices are the old internals filter AND a prefix list; the complement is the rest.
        'internals-handles' = 'FullyQualifiedName~LiteDB.Internals.&FullyQualifiedName!~LiteDB.Internals.Shared&FullyQualifiedName!~LiteDB.Internals.Mvcc&(FullyQualifiedName~LiteDB.Internals.TransactionHandle)'
        'internals-wal' = 'FullyQualifiedName~LiteDB.Internals.&FullyQualifiedName!~LiteDB.Internals.Shared&FullyQualifiedName!~LiteDB.Internals.Mvcc&(FullyQualifiedName~LiteDB.Internals.WalCombined|FullyQualifiedName~LiteDB.Internals.EncryptedWal)'
        'internals-failed-sync' = 'FullyQualifiedName~LiteDB.Internals.&FullyQualifiedName!~LiteDB.Internals.Shared&FullyQualifiedName!~LiteDB.Internals.Mvcc&FullyQualifiedName!~LiteDB.Internals.TransactionHandle&FullyQualifiedName!~LiteDB.Internals.WalCombined&FullyQualifiedName!~LiteDB.Internals.EncryptedWal&FullyQualifiedName~LiteDB.Internals.FailedSync'
        internals = 'FullyQualifiedName~LiteDB.Internals.&FullyQualifiedName!~LiteDB.Internals.Shared&FullyQualifiedName!~LiteDB.Internals.Mvcc&FullyQualifiedName!~LiteDB.Internals.TransactionHandle&FullyQualifiedName!~LiteDB.Internals.WalCombined&FullyQualifiedName!~LiteDB.Internals.EncryptedWal&FullyQualifiedName!~LiteDB.Internals.FailedSync'
        # Windows x64 spent 125-190 s in remaining; regressions are about 60% of it.
        'regressions-foreign-wal' = 'FullyQualifiedName!~LiteDB.Tests.Issues.&FullyQualifiedName!~LiteDB.Tests.Engine.&FullyQualifiedName!~LiteDB.Tests.QueryTest.&FullyQualifiedName!~LiteDB.Internals.&FullyQualifiedName~LiteDB.Tests.Regressions.&FullyQualifiedName~LiteDB.Tests.Regressions.ForeignWal_Tests'
        'remaining-regressions' = 'FullyQualifiedName!~LiteDB.Tests.Issues.&FullyQualifiedName!~LiteDB.Tests.Engine.&FullyQualifiedName!~LiteDB.Tests.QueryTest.&FullyQualifiedName!~LiteDB.Internals.&FullyQualifiedName~LiteDB.Tests.Regressions.&FullyQualifiedName!~LiteDB.Tests.Regressions.ForeignWal_Tests'
        # Windows x64 .NET 10 aborted remaining at the 300 s limit: the FileStorage classes took
        # 166 s of it, half of that in StorageCallerCode (docs/ci-partition-capacity.md).
        'storage-caller-code' = 'FullyQualifiedName~LiteDB.Tests.Database.StorageCallerCode_Tests'
        storage = 'FullyQualifiedName~LiteDB.Tests.Database.Storage&FullyQualifiedName!~LiteDB.Tests.Database.StorageCallerCode_Tests'
        expressions = 'FullyQualifiedName~LiteDB.Tests.Expressions.'
        remaining = 'FullyQualifiedName!~LiteDB.Tests.Issues.&FullyQualifiedName!~LiteDB.Tests.Engine.&FullyQualifiedName!~LiteDB.Tests.QueryTest.&FullyQualifiedName!~LiteDB.Internals.&FullyQualifiedName!~LiteDB.Tests.Regressions.&FullyQualifiedName!~LiteDB.Tests.Database.Storage&FullyQualifiedName!~LiteDB.Tests.Expressions.'
    }
    # Windows and macOS legs run the partitions in three workflow steps, each under its own
    # unchanged step limit: each of these names starts the next shard.
    # Every shard verifies and declares the complete set; the Safety evidence job
    # then requires a result for every partition, whichever step ran it.
    $shardStarts = @('engine-files', 'shared')
    $selected = @($groups.Keys)
    if ($PartitionShard) {
        $shard, $shardCount = $PartitionShard -split '/' | ForEach-Object { [int]$_ }
        if ($shardCount -ne $shardStarts.Count + 1 -or $shard -gt $shardCount) {
            throw "PartitionShard $PartitionShard does not match the $($shardStarts.Count + 1) configured shards."
        }
        $names = @($groups.Keys)
        $bounds = @(0) + @($shardStarts | ForEach-Object { [array]::IndexOf($names, $_) }) + @($names.Count)
        if (@($bounds | Where-Object { $_ -lt 0 }).Count) { throw 'A shard start names no partition.' }
        $selected = @($names[$bounds[$shard - 1]..($bounds[$shard] - 1)])
        Write-Host "Partition shard $PartitionShard runs: $($selected -join ', ')"
    }
    $results = Join-Path $repoRoot 'LiteDB.Tests/TestResults'
    New-Item -ItemType Directory -Force $results | Out-Null
    & $PSCommandPath -RuntimeMajor $RuntimeMajor -Framework $Framework -Architecture $Architecture `
        -RuntimeDirectory $RuntimeDirectory -VerifyPartitions ($groups | ConvertTo-Json -Compress) `
        -DiscoveryFile (Join-Path $results 'discovered-tests.txt')
    if ($LASTEXITCODE -ne 0) { throw 'Test partitions do not cover every test exactly once.' }
    # Record what this leg tested so the Safety evidence job can prove the run is
    # complete and current (.github/scripts/check_test_evidence.py).
    $build = Join-Path $repoRoot 'LiteDB.Tests/bin/Release/build-evidence.json'
    $evidence = [ordered]@{
        schemaVersion = 1
        job = $env:GITHUB_JOB
        matrix = if ($env:LITEDB_EVIDENCE_MATRIX) { $env:LITEDB_EVIDENCE_MATRIX | ConvertFrom-Json } else { $null }
        sha = (& git -C $repoRoot rev-parse HEAD)
        tree = (& git -C $repoRoot rev-parse 'HEAD^{tree}')
        buildSha = if (Test-Path $build) { (Get-Content $build -Raw | ConvertFrom-Json).sha } else { $null }
        runtimeMajor = $RuntimeMajor
        framework = $Framework
        architecture = $Architecture
        runtimeDescription = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
        format = 'trx'
        discovery = 'discovered-tests.txt'
        partitions = [ordered]@{}
    }
    foreach ($group in $groups.GetEnumerator()) { $evidence.partitions[$group.Key] = "TestResults-$($group.Key).trx" }
    $evidence | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $results 'evidence-leg.json') -Encoding utf8
    $failed = @()
    foreach ($group in $groups.GetEnumerator()) {
        if ($selected -notcontains $group.Key) { continue }
        Write-Host "Running complete-suite partition: $($group.Key)"
        & $PSCommandPath -RuntimeMajor $RuntimeMajor -Framework $Framework -Architecture $Architecture `
            -RuntimeDirectory $RuntimeDirectory -Filter $group.Value -ResultFile "TestResults-$($group.Key).trx"
        if ($LASTEXITCODE -ne 0) { $failed += $group.Key }
    }
    if ($failed.Count) { throw "Test partitions failed: $($failed -join ', ')" }
    exit 0
}

# The SDK running VSTest can have other runtimes installed. Pin testhost to the
# isolated installation; roll net8.0 forward there when testing on .NET 9.
$env:DOTNET_ROLL_FORWARD = 'LatestMajor'
$env:DOTNET_MULTILEVEL_LOOKUP = '0'
$env:LITEDB_EXPECTED_RUNTIME_MAJOR = [string]$RuntimeMajor
$env:LITEDB_EXPECTED_ARCHITECTURE = $Architecture
$assembly = Join-Path $repoRoot "LiteDB.Tests/bin/Release/$Framework/LiteDB.Tests.dll"

# A partition set must place every discovered test method in exactly one session:
# a gap would silently skip tests, an overlap would run them twice.
if ($VerifyPartitions) {
    $partitions = $VerifyPartitions | ConvertFrom-Json
    $listing = Join-Path $temporary "litedb-partition-tests-$([guid]::NewGuid().ToString('N')).txt"
    & dotnet vstest $assembly "/Framework:.NETCoreApp,Version=v$RuntimeMajor.0" "/Platform:$Architecture" `
        /ListFullyQualifiedTests "/ListTestsTargetPath:$listing" -- "RunConfiguration.DotNetHostPath=$testHost" | Out-Null
    if ($LASTEXITCODE -ne 0 -or !(Test-Path $listing)) { throw 'Could not list the test methods.' }
    $names = @(Get-Content $listing | Where-Object { $_ })
    if ($DiscoveryFile) { Move-Item -Force $listing $DiscoveryFile } else { Remove-Item $listing }
    $problems = @()
    foreach ($name in $names) {
        $matched = @($partitions.PSObject.Properties | Where-Object {
            $allClausesMatch = $true
            foreach ($clause in ($_.Value -split '&')) {
                $clauseMatches = $false
                foreach ($alternative in ($clause -split '\|')) {
                    $alternative = $alternative.Trim('() ')
                    if ($alternative -like 'FullyQualifiedName!~*') {
                        $clauseMatches = $clauseMatches -or !$name.Contains($alternative.Substring(20), [StringComparison]::OrdinalIgnoreCase)
                    }
                    elseif ($alternative -like 'FullyQualifiedName~*') {
                        $clauseMatches = $clauseMatches -or $name.Contains($alternative.Substring(19), [StringComparison]::OrdinalIgnoreCase)
                    }
                    else { throw "Unsupported partition clause: $alternative" }
                }
                if (!$clauseMatches) {
                    $allClausesMatch = $false
                    break
                }
            }
            $allClausesMatch
        } | ForEach-Object { $_.Name })
        if ($matched.Count -ne 1) { $problems += "$name -> [$($matched -join ', ')]" }
    }
    Write-Host "Partition coverage: $($names.Count) test methods, $($problems.Count) not in exactly one partition."
    $problems | Select-Object -First 20 | ForEach-Object { Write-Host "  $_" }
    exit ([int]($problems.Count -ne 0))
}

$results = Join-Path $repoRoot 'LiteDB.Tests/TestResults'
$resultPath = Join-Path $results $ResultFile
if (Test-Path $resultPath) { Remove-Item $resultPath }
$arguments = @(
    'vstest', $assembly,
    "/Framework:.NETCoreApp,Version=v$RuntimeMajor.0", "/Platform:$Architecture",
    "/Settings:$(Join-Path $repoRoot 'tests.runsettings')", "/ResultsDirectory:$results",
    "/Logger:trx;LogFileName=$ResultFile", '/Logger:console;verbosity=minimal'
)
if ($Filter) { $arguments += "/TestCaseFilter:($Filter)|FullyQualifiedName~TestHost_Tests" }
# Per-test inactivity capture distinguishes a stalled Shared operation from a
# session that simply exhausts its unchanged 300-second cumulative budget.
if ($Filter -match 'Shared') {
    $arguments += '/Blame:CollectHangDump;TestTimeout=120s;HangDumpType=mini'
}
else {
    # Other partitions also capture evidence before the unchanged session ceiling.
    $arguments += "/Blame:CollectHangDump;TestTimeout=$($HangTimeoutSeconds)s;HangDumpType=mini"
}
$arguments += '--', "RunConfiguration.DotNetHostPath=$testHost"
& dotnet @arguments
$exitCode = $LASTEXITCODE
if ($exitCode -ne 0 -and !(Test-Path $resultPath)) {
    # VSTest occasionally exits on macOS runners without any output or result file
    # (seen in the query partition). Missing results can also mean a crash after
    # test entry. Retry only for diagnostics; the original failure remains fatal.
    Write-Host "VSTest exited with $exitCode and wrote no result file ($resultPath); retrying once with diagnostics."
    $diag = Join-Path $results "vstest-diag-$([IO.Path]::GetFileNameWithoutExtension($ResultFile)).log"
    $retry = @($arguments[0..($arguments.IndexOf('--') - 1)]) + "/Diag:$diag" + @($arguments[$arguments.IndexOf('--')..($arguments.Count - 1)])
    & dotnet @retry
    $retryExitCode = $LASTEXITCODE
    foreach ($log in @(Get-ChildItem -Path $results -Filter 'vstest-diag-*' -ErrorAction SilentlyContinue)) {
        Write-Host "--- last lines of $($log.Name)"
        Get-Content $log.FullName -Tail 40 | ForEach-Object { Write-Host $_ }
    }
    if ($retryExitCode -ne 0 -and !(Test-Path $resultPath)) { Write-Host "Retry also wrote no result file." }
    Write-Host "::error::VSTest originally exited with $exitCode without results ($resultPath). Diagnostic retry exited with $retryExitCode; this partition remains failed."
}
if ($exitCode -ne 0) { exit $exitCode }

# A green run must actually execute these guards, including filtered CI jobs.
[xml]$report = Get-Content $resultPath
foreach ($guard in @('RequestedRuntimeAndArchitecture_AreActuallyRunning', 'LoadedLibrary_ContainsTheRequiredEngineTestHooks')) {
    $passed = @($report.TestRun.Results.UnitTestResult | Where-Object {
        $_.testName.EndsWith($guard) -and $_.outcome -eq 'Passed'
    })
    if ($passed.Count -ne 1) { throw "Required CI guard did not pass: $guard" }
}
