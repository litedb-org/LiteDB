# CI partition capacity

`scripts/run-ci-tests.ps1 -PartitionSuite` runs disjoint slices in separate
sessions. `tests.runsettings` retains the intentional 300-second session limit.
A timing regression still needs investigation; splitting sessions does not
establish that database operations have acceptable performance.

## Windows timing evidence

Downloaded TRX artifacts from all twelve modern Windows legs of each reference
run. The first two and fourth runs were fully green; the third was not. Only
its cleanly completed engine/shared-process sessions inform capacity; the failed x86
.NET 10 engine session (222.4 s, one AllocationProcess failure) is excluded.

| Run | Slowest clean x86 engine wall span | Slowest clean x86 shared-process wall span |
| --- | ---: | ---: |
| [40299652691](https://github.com/litedb-org/LiteDB/actions/runs/40299652691), #3129 | 251.1 s | 239.9 s |
| [40305753724](https://github.com/litedb-org/LiteDB/actions/runs/40305753724), #3061 | 255.1 s | 243.7 s |
| [40277572225](https://github.com/litedb-org/LiteDB/actions/runs/40277572225), #3059 | 182.3 s | 236.1 s |
| [40352465353](https://github.com/litedb-org/LiteDB/actions/runs/40352465353), refreshed #3061 | 249.7 s | 239.2 s |

## .NET Framework capacity

The Framework legs use the native xunit.console runner and currently execute the
whole assembly in one session. Run [40379238513](https://github.com/litedb-org/LiteDB/actions/runs/40379238513)
completed `net462` in 1,048 seconds (17:28) but its `net481` leg was cancelled
at the 20-minute job limit after 1,215 seconds (20:15), before it could report a
result. The earlier complete #3127 run [40258582707](https://github.com/litedb-org/LiteDB/actions/runs/40258582707)
took 1,079 seconds (17:59) for `net481` and 690 seconds (11:30) for `net462`.

Partitioning this separate xunit.console path would require replacing the
single XML evidence partition and adding equivalent discovery/result accounting;
the full assembly is retained so no Framework tests are filtered out. Its job
timeout is therefore raised to **35 minutes** (2,100 seconds). Even the current
1,215-second cancellation point leaves 885 seconds, or 42.1% headroom, and the
previous completed `net481` run leaves 1,021 seconds, or 48.6%. This is a timeout
capacity guard, not a claim that the Framework suite is fast; future growth or
another cancellation should trigger a dedicated xunit partitioning change.

Two runs on `dev` were then cancelled at 35 minutes with no failed test:
[51986452792](https://github.com/litedb-org/LiteDB/actions/runs/51986452792) after 7,313 results and
[51989636564](https://github.com/litedb-org/LiteDB/actions/runs/51989636564) after 7,188. The last complete run,
[51983341438](https://github.com/litedb-org/LiteDB/actions/runs/51983341438), had 7,460 results in 34:49. The two
commits after it (#3250, #3253) add tests, and `RepeatedLocalHour_Tests` went from 123 to 255 seconds. With them the
suite also finished in 32:32 (attempt 2 of 51989636564) and 34:26
([52143312123](https://github.com/litedb-org/LiteDB/actions/runs/52143312123)), so 35 minutes is enough on some runners
only. The limit is now **60 minutes**, 42% headroom over the slowest complete run. A cut-off leg blocks the prerelease,
which needs a complete `net481` leg. The split into sessions, described next, is the real fix.

### Framework sessions (supersedes the single session above)

That growth came. On phase 3 the single session needed 28.6 min (net462, CI
[49041620946](https://github.com/litedb-org/LiteDB/actions/runs/49041620946)) to
29.4 min (CI [49004953417](https://github.com/litedb-org/LiteDB/actions/runs/49004953417))
of the 35-minute job; on phase 4 the net462 job was cancelled at the limit after
all 6,383 cases had passed in 1,989 s (CI
[49041626827](https://github.com/litedb-org/LiteDB/actions/runs/49041626827),
job 150849158357). Each Framework leg now runs as three jobs
(matrix `framework` x `session`), each with the job limit:

| session | xunit.console filter | net462 test time, phase 3 / phase 4 |
|---|---|---|
| `engine` | `-namespace LiteDB.Tests.Engine` | 550 s / 781 s |
| `query-issues-regressions` | `-namespace` LiteDB.Tests.QueryTest, .Issues, .Regressions | 649 s / 727 s |
| `complement` | `-nonamespace` for each of those four | 419 s / 479 s |

The named sessions include whole namespaces and the complement excludes every one
of them with the same xunit matcher, so the sessions are disjoint and their union
is the whole assembly; a new namespace lands in the complement. Written as the
runner's clauses (`FullyQualifiedName~LiteDB.Tests.Engine.`, ...; the complement as
the conjunction of `!~` clauses), the exhaustive verifier of `run-ci-tests.ps1`
reports 3,222 methods with 0 not in exactly one session. Applied to the base
net462 results, the split puts 1,271 + 3,449 + 1,622 = 6,342 cases (phase 3) and
1,462 + 3,301 + 1,619 = 6,382 cases (phase 4) each in exactly one session. Each
job declares its one session in `evidence-leg.json`, and `ci-evidence.json` lists
`session` as a leg dimension, so Safety evidence requires a clean, nonempty result
from every framework x session job.

Every leg must also prove its runtime and architecture with
`TestHost_Tests.RequestedRuntimeAndArchitecture_AreActuallyRunning`. On the x64 legs
every VSTest partition adds `|FullyQualifiedName~TestHost_Tests`; xunit.console ANDs
filter kinds, so the `query-issues-regressions` and `complement` jobs run
`-class LiteDB.Tests.Engine.TestHost_Tests` in a second, guard-only pass with its own
result file, declared as partition `host-guard` (the `engine` session contains the
class already). As on x64, the verifier evaluates the session filters only, without
the guard addition: each method, `TestHost_Tests` included, belongs to exactly one
session, and the guard pass reruns that class on purpose in every other session. No test, case, assertion or timeout changes.
With about 4-5 minutes of build per job, the largest phase 4 session uses about
18 of 35 minutes.

On `dev` the same split came with PR #3254, after `net481` had reached the 35-minute limit in run
[51903711622](https://github.com/litedb-org/LiteDB/actions/runs/51903711622). The job limit there and here is now 60 minutes.

The new filters regroup each TRX result using its TestDefinitions class/method
name and VSTest's case-insensitive FullyQualifiedName matching. Sum the recorded
result durations for each new slice, excluding the two repeated TestHost guards.
These sums estimate work, not future session wall times: host startup, shutdown,
and runner variability still need margin and fresh Windows validation.

| Slice | Maximum estimated test-duration sum across available x86 evidence |
| --- | ---: |
| engine-shared | 120.8 s |
| engine-allocation-wal | 97.5 s |
| engine-allocation-stress | 145.9 s |
| engine-allocation (complement) | 32.2 s |
| engine (complement) | 93.6 s |
| shared-mapped-process | 81.4 s |
| shared-upgrade-process | 82.7 s |
| shared-process (complement) | 116.5 s |

On the slowest green x86 engine leg (windows-2022 / .NET 9 in 40305753724),
the pre-split engine slices estimate 114.2 / 45.7 / 93.6 seconds, respectively.
The allocation values in the table are superseded by the transient-stall split
below; every resulting allocation session remains below the 180-second target.
The old shared-process maximum exceeds 70% of the budget, so it is split too.
In the original three runs, the largest other x86 partition was mvcc at
161.1 seconds. The refreshed run has one engine-index session at 212.7 seconds
(70.9% of the budget), on windows-latest x86 / .NET 10. Two existing
IndexMigrationPowerLoss cases account for 186.3 seconds there; the other five
x86 engine-index sessions take 22.3–37.5 seconds. This outlier crosses the 70%
capacity-review threshold and needs fresh Windows observation. Its existing
partition membership and the 300-second limit are retained.

Run 40352465353 tests the exact tree of `dev` at `6cd2cd362`, including #3058
and #3061. Its slowest x86 engine leg estimates 100.4 / 62.9 / 84.7 seconds
for the three pre-split engine slices. Across the four reference runs, all six
original split-slice estimates stay below 121 seconds. Newly added
regression tests leave the x86 remaining partition at a maximum 94.3 seconds of
test-duration sum in the refreshed run (95.9 seconds measured wall span).

## Measured allocation capacity and split (round 2)

Run [40367004916](https://github.com/litedb-org/LiteDB/actions/runs/40367004916)
tested head `7f46f15835bdd6fe4dcf204b29319dcdd29d4e45` through merge candidate
`f8b6017e3a51bbb5566e9e13200fa9a2abb9ddaa`. The new allocation session on
[windows-latest x86 / .NET 8](https://github.com/litedb-org/LiteDB/actions/runs/40367004916/job/121729629845)
passed 104/104 results but took **277.291 seconds**, leaving only **7.57%**
headroom. This fails the requested minimum **40% headroom** (at most 180 seconds
per session). This was a **transient single-leg stall** during one contiguous
interval; it is not evidence that every allocation run has a persistent
277-second cost. The earlier regrouped estimates did not protect the session
against this outlier, so the allocation classes are now split into disjoint
sessions.

Ranked individual results from artifact `test-results-test-windows-3` against the
retained original `test-results-test-windows-0` TRX from
[x64 / .NET 8 attempt 1](https://github.com/litedb-org/LiteDB/actions/runs/40367004916/job/121729629610):

| Class | Cases | x86 duration sum (s) | x64 duration sum (s) |
| --- | ---: | ---: | ---: |
| AllocationWalFailure | 26 | 97.469 | 3.204 |
| AllocationConcurrent | 4 | 53.839 | 0.771 |
| AllocationPowerLoss | 6 | 47.277 | 4.651 |
| AllocationOracle | 4 | 44.769 | 0.418 |
| AllocationPublication | 38 | 22.068 | 8.108 |
| AllocationProcess | 12 | 8.098 | 5.276 |
| AllocationFailure + AllocationPublicationFailure | 12 | 1.986 | 1.409 |

The two guards contribute another 0.007 / 0.003 seconds. Total test-duration
sums are 275.512 / 23.839 seconds; session wall spans are 277.291 / 25.441
seconds. The x64 job failed an unrelated engine-shared case, but this allocation
session completed cleanly. Its replacement artifact from attempt 2 instead
records 63.605 seconds wall time and 61.829 seconds of test durations; these
attempts must not be confused. All other five x86 allocation sessions in this
run take 26.063, 27.475, 32.950, 33.081 and 25.646 seconds.

The new selectors assign the retained x86 timings as follows:

| New session | Classes | x86 duration sum (s) | Headroom to 180 s |
| --- | --- | ---: | ---: |
| `engine-allocation-wal` | `AllocationWalFailure_Tests` | 97.469 | 82.531 s |
| `engine-allocation-stress` | `AllocationConcurrent_Tests`, `AllocationPowerLoss_Tests`, `AllocationOracle_Tests` | 145.885 | 34.115 s |
| `engine-allocation` (complement) | `AllocationPublication_Tests`, `AllocationProcess_Tests`, `AllocationPublicationFailure_Tests`, `AllocationFailure_Tests`, and future allocation classes | 32.152 | 147.848 s |

These sums are disjoint and total the original 275.512 seconds of test work,
while each session is below the documented 180-second target even under the
observed stall timings. Session wall time still includes host and runner
overhead, so a fresh Windows x86 run remains the required CI validation.

The largest individual x86 cases are encrypted power-loss/tail (25.677 seconds),
plain and encrypted failed-safepoint rollback (24.125 / 18.042 seconds), and
plain power-loss/hole (16.466 seconds). All four oracle cases take 9.162–13.930
seconds, versus 0.094–0.117 seconds on the original x64 leg. All four concurrency
cases take 13.054–13.800 seconds, versus 0.165–0.225 seconds. Across the **17
cases exceeding three seconds**, the excess over x64 is **229.947 seconds**:
17 × 13.526 seconds on average. They account for **91.37%** of the total
251.673-second per-test excess. These 17 cases do not start child processes.

The timing sequence matters: 19 torn-WAL cases first complete below two seconds
each; the last five take 6.901–11.443 seconds. The next two safepoint, four
oracle, four concurrency and first two power-loss cases are slow. The remaining
four power-loss cases return to 0.479–2.436 seconds. The contiguous slow interval
is approximately 17:26:41–17:30:35 UTC. This establishes a transient slowdown
across several non-process test paths, but does **not** identify the blocked
operation or justify attributing it to runner variance, disk latency, GC or x86.

The two proposed process-helper explanations do not account for the excess:

- `AllocationProcess` takes 8.098 seconds for all 12 cases, only 2.822 seconds
  above x64. Each case, including child start, barrier, kill, release wait and
  repeated recovery, finishes in 0.567–1.122 seconds on the affected x86 leg.
- `WindowsFileRelease.WaitForFiles` does not identify handle owners. Its caller,
  `MvccProcess.ReleaseFiles`, excludes shared files when a parent/peer remains
  open. AllocationProcess kills its child before the parent opens recovery.
  `WaitForFiles` throws the first sharing violation at its deadline; it does not
  silently continue after five seconds. A permanent parent-held lock would fail
  the test. The slow non-process cases never call this helper. Their TempFile
  disposal uses `Retry`, which also throws at its deadline for a persistent lock.

The retained x86 worker-diagnostics artifact is an intentional dump smoke test
at 17:42:53 UTC, after this interval, and supplies no stack evidence for it.
Root cause remains unresolved. Capture timed file open/write/flush calls,
sharing retries, runtime pauses and thread waits on the affected Windows leg,
keeping the original system-temp volume and existing assertions. A green rerun
or an estimated redistribution alone would not establish a root-cause fix.
The partition split addresses the documented capacity contract without changing
the 300-second policy; the fresh Windows measurement will determine whether the
transient stall recurs.

## Coverage and accounting

The existing rebuild, compact, and index engine slices retain their membership.
`engine-shared` selects Shared names within the old engine complement, including
CrossProcess_Shared, SharedReaderModel, and shared coordination families.
`engine-allocation-wal` and `engine-allocation-stress` select the named heavy
classes; `engine-allocation` is their complement and includes AllocationProcess
plus future Allocation classes automatically.
`engine` retains the rest, including TimeoutAfterWalRestore and Coordinator
families. SharedMappedProcess and SharedCoordinationUpgradeProcess each get a
session; other process tests remain in shared-process.

Every suite first checks unfiltered discovery and requires:
`Partition coverage: N test methods, 0 not in exactly one partition`.
The final remaining complement continues to include new namespaces automatically.
Each session still executes both runtime/architecture and engine-hook guards.
The guard methods intentionally repeat. Subtract `2 * (partition count - 1)`
from total result counts and compare case counts per method with the original
suite.

`evidence-leg.json` is generated from the same groups table. The Safety evidence
checker enumerates that manifest rather than hard-coding partition names, so new
slices get the existing nonempty, clean-completion, discovery, and guard checks.
The workflow matrix and its ci-evidence.json expectations are unchanged. No tests,
assertions, concurrency, fault injection or skips change; modern sessions retain
their 300-second limit, while the Framework job limit is raised as documented
above.

For a before/after case-count comparison, the original Linux TRX artifacts in
40299652691 tested merge commit `68396de72448b4e7e7cd62f149d2377ed312cefe`.
Its Git tree (`8e76ad7a9e1badc3eb3d3528d959e912a6e16285`) exactly equals
`dev` commit `74ecf5c0c09ce1591fc4f203503e791f88580de1`, the base of this
partition change. Those original 12-partition suites report 5,246 rows, or
5,224 cases after removing repeated guards. Unfiltered discovery alone reports
only 5,097 rows because some theories expand their data only at execution; use
the original TRX case counts per method when comparing complete suite totals.

The refreshed baseline is the original 12-partition Linux net8/net10 suites in
run 40352465353. Their tested merge commit `44366286ddb909fd92170b6ea4df1a7ad614a5f5`
has tree `e8cccd2df6ee104181ef12a5f391a8f5ce9382f9`, identical to `dev` at
`6cd2cd362fdd63ca8bd6225fde4b44b48fc11ad0`. Each baseline has 5,406 passed,
three existing skips, and 5,409 rows: 5,387 cases after subtracting 22 repeated
guards. The 18-partition equivalent has 34 repeated guards, so its matching
total is 5,421 rows. This baseline includes the new WAL safety coverage.
`AllocationWalFailure_Tests` belongs to engine-allocation-wal; the concurrent,
power-loss and oracle classes belong to engine-allocation-stress; all five LegacyWal
classes, WalWriteFailureWindow, and the other new regression classes belong to
remaining. Discovery checks every method, including these classes, against all
18 selectors before execution.

Fresh Linux net8/net10 suites on the refreshed source should complete all 18
partitions with 5,418 passed, the same three existing skips, and 5,421 rows.
After removing 34 repeated guards, both match all 5,387 baseline cases, including
per-method counts, test-case names and outcomes. Both discovery verifiers report
2,449 entries (2,447 distinct method names), with zero gaps or overlaps. Removing
or duplicating allocation fails with 11 coverage problems on each target, and
missing-result controls reject each of the six additional partition names.
The largest measured local sessions are engine-shared at 185.3 seconds on net8
and 185.6 seconds on net10; these Linux spans do not predict Windows wall times.


## Phase 3 mapped Shared capacity

Run [40521868246](https://github.com/litedb-org/LiteDB/actions/runs/40521868246)
used the same `shared` session for 684 non-process cases plus two host guards.
Linux x64 .NET 8 completed 358 cases totaling **288.907 seconds** before the
300-second session abort; its last completion was 9.55 seconds before abort.
ARM64 .NET 8/9/10 completed 449/395/473 cases, totaling
**298.096/296.187/298.118 seconds**, with their last completions only
0.35/2.37/0.43 seconds before the session finished. These are serial test-work
sums from TRX results, not time spent waiting for a single unfinished operation.
The complete x64 .NET 9/10 sessions passed 686 results with
**258.727/268.930 seconds** of test work. The failed sessions exhausted their
cumulative budget while still progressing; they do not establish a futex deadlock.
This classification is limited to those aborts and does not rule out other races.

Regrouping each TRX result by its TestDefinitions class/method (not its display
name or theory arguments) preserves every case. The new sessions select:

| Session | Complete net9/net10 case count, excluding guards | Maximum retained test-work seconds |
| --- | ---: | ---: |
| shared-maintenance-crash | 68 | 130.228 |
| shared-final-close | 37 | 51.473 |
| shared-rebuild | 48 | 53.620 |
| shared-writer-tenure | 63 | 20.290 |
| shared (complement) | 468 | 94.988 |

The maxima include the partial failed Linux sessions. The complement and tenure
were not fully reached in those sessions; their complete measurements come from
x64 net9/net10. These sums estimate capacity, not future wall times. Fresh hosted
qualification must complete every session, including the unchanged process and
legacy Shared classes. No session timeout, assertion, fault cut or concurrency
is relaxed. The existing exhaustive discovery verifier and evidence manifests
include all 22 sessions; four new sessions add eight repeated host-guard results.

Shared filters also enable VSTest's blame-hang collector with a **120-second
per-test inactivity timeout** and mini dumps. The unchanged 300-second session
limit still catches cumulative exhaustion. Sequence XML and dump files are
uploaded with each leg's TRX artifacts, including failures, so a genuinely stalled
operation has diagnostic evidence instead of only an unnamed host abort.

The mapped macOS integration also exceeded the 300-second session limit on Intel
.NET 8 in `SharedOneFileMaintenanceCrash_Tests`: 57 results passed before the
abort, with no failed assertion and 13 expected results missing. Its 68 selected
cases now use separate death (42), repeated recovery (14), and rollback (12)
sessions. Full CI uses a complement for rollback and future theories; macOS
qualification discovers the existing theory methods and runs guards in every
session. All crash cuts, per-case repetitions and the 300-second limit remain.

## Integrated handle qualification on Intel macOS

Exact candidate `9cbc26ce3df5b993a42902986848c7b0c15db818`, Full CI
[42484774610](https://github.com/litedb-org/LiteDB/actions/runs/42484774610),
exhausted the `shared` session on Intel .NET 8 after 260 passing results.
The last completion was 0.17 seconds before the 300-second abort; no assertion
failed. The same-head completed Intel .NET 9 session had 538 results including
two guards and 291.166 seconds of test work excluding guards. This establishes
aggregate capacity exhaustion for that abort; it does not establish a deadlock
or explain differences in operation timings between runners.

Retained class aggregates in
[the timing fixture](../.github/scripts/fixtures/p4-intel-shared-capacity.json)
cover both the partial net8 and complete net9 session. Disjoint warm, maintenance,
recovery, reader and complementary sessions preserve all cases and the existing
300-second ceiling. Each session still includes runtime/hooks guards, and the
existing exhaustive discovery check requires every discovered method exactly once.

| Session | Partial net8 work (s) | Complete net9 work (s) |
| --- | ---: | ---: |
| shared-warm | 3.192 | 64.140 |
| shared-maintenance | 58.273 | 33.884 |
| shared-recovery | 101.166 | 66.156 |
| shared-readers | 8.259 | 28.554 |
| shared complement | 124.288 | 98.431 |

The capacity regression test fails before the split and passes after, requiring
at most 180 seconds of retained work per session. Partial samples do not measure
unreached cases; these sums estimate capacity rather than future wall time.
Fresh hosted completion of every partition on the exact candidate remains the
qualification gate. Runtime performance and physical power loss are separate
questions; no benchmark or physical-device reset is claimed by this split.

On the integrated phase 3/4 tree the Windows x64 split below replaces these four
slices (its three slices and complement cover the same `shared` selection). The
capacity test still checks every retained Intel class against the merged table:
each class has exactly one owner and no session exceeds 180 seconds of retained work.

## Windows x64 shared complement split

The `shared` complement above grew with later Phase 3 classes. In Full CI
[48947830329](https://github.com/litedb-org/LiteDB/actions/runs/48947830329)
(and its base run 48923890952), Windows x64 executed 640 cases in that session.
The .NET 10 legs completed only 615 (windows-latest) and 622 (windows-2022) cases,
with 289 s and 297 s of test work, before the 300-second session abort. None
failed. The .NET 8 and .NET 9 legs finished with 228-268 s of test work. WAL
truncation next to peers adds about 41 s more (TruncateLeases, TruncateRestored,
Truncate, TruncateFence, TruncateBackoff, EmptyLog and WalHeld, measured on
windows-latest x64 .NET 8 in run 48928767989).

The session is therefore split into three slices and a complement. Each slice is
the old `shared` filter AND one list of class prefixes. The complement is the old
filter AND NOT every prefix. Their union is the old selection, so classes added
later still land in the complement. Estimates use the windows-2022 x64 .NET 10
TRX of 48947830329 plus the truncation classes above:

| Session | Class prefixes (`LiteDB.Internals.`) | Estimated test work |
| --- | --- | ---: |
| shared-reuse-recovery | SharedOneFileProductionReuse, SharedOneFileReuse, SharedOneFileRecoveryCuts, SharedOneFileConversionPowerLoss, SharedOneFileReplacementReplay, SharedOneFileEnvelopeCut | ~80 s |
| shared-warm-readers | SharedOneFileWarm, SharedOneFileAbandoned, SharedOneFileTenureAbandonedReader, SharedReaderCleanup | ~70 s |
| shared-truncate-dispose | SharedOneFileTruncate, SharedOneFileWalHeld, SharedOneFileEmptyLog, SharedOneFileDisposeCompletion, SharedDisposeCompletion, SharedOneFileMaintenance (crash classes stay in their sessions) | ~95 s |
| shared (complement) | everything else of the old selection | ~110 s |

On the integration tree, the runner's exhaustive verifier reports 3,176 discovered
methods, with 0 that are not in exactly one partition, for both the old 25-session
table and the new 28-session table. The old `shared` session had 266 methods. The
new sessions hold 14 + 45 + 55 + 152 = 266 of them, the same set, and no other
test changes session. VSTest's own `/TestCaseFilter` selection
(`/ListFullyQualifiedTests`) matches the verifier for each new filter. The
300-second limit, assertions and cases are unchanged. Each new session adds the
two repeated host-guard results.

## Windows step shards and the remaining split

With every shared session completing, the 28 partitions take about 41 minutes on
windows-latest x64, but the step that runs them is limited to 40 minutes. On
e0938a5d9, CI [48969662739](https://github.com/litedb-org/LiteDB/actions/runs/48969662739)
(.NET 10) and Full CI [48969665545](https://github.com/litedb-org/LiteDB/actions/runs/48969665545)
(.NET 8) passed every partition up to `remaining`, then the step limit expired in
`remaining`. The .NET 10 leg of that Full CI finished at 40.1 minutes. The limit
is kept, so a slowdown in the tests stays visible.

- `remaining` is split. `remaining-regressions` holds `LiteDB.Tests.Regressions.`
  (about 80 s of the 131 s of test work on windows-latest x64 .NET 8 in 48947830329),
  and the complement `remaining` holds everything else. The verifier reports 3,176
  methods with 0 problems. The old `remaining` had 524 discovered entries; the new
  sessions hold 116 + 410 of them, the same set, and no other test changes session.
  VSTest's own filter selection matches.
- `run-ci-tests.ps1 -PartitionSuite -PartitionShard i/2` runs only shard `i`.
  Shard 1 runs the partitions before `shared-maintenance-crash-death` (15 sessions);
  shard 2 runs that one and the rest (14). Every shard still runs the exhaustive
  verifier and writes the complete `evidence-leg.json`, so the Safety evidence job
  requires a result for every partition. The Windows test job runs the shards as
  two steps, each with the unchanged 40-minute limit. The second step runs even
  after the first fails. The macOS test job uses the same two steps (below); Linux
  and ARM64 still run all partitions in one step.

Wall times on windows-latest x64 .NET 8 in 48969665545 put shard 1 at about
1,230 s and shard 2 at about 1,220 s, plus about one minute of verification
each: roughly 21-22 of 40 minutes per step. The runner tests check that the two
shards are disjoint, that their union is every declared partition, and that a
shard spec not matching the configured count is refused.

## macOS step shards

On macos-latest the full-tier test jobs took 31-38 minutes once the Phase 3
partitions were added (15-18 minutes on Phases 1 and 2), and slow hosts then exceeded the 40-minute
step limit with no failed test: CI
[49638137428](https://github.com/litedb-org/LiteDB/actions/runs/49638137428) (.NET 10)
and [49638134342](https://github.com/litedb-org/LiteDB/actions/runs/49638134342)
(.NET 8, .NET 10) timed out while partitions were still running, and the Safety
evidence job failed only on the missing results. The limit is kept. The macOS test
job now runs `-PartitionShard 1/2` and `2/2` as two steps with the same boundary
and arguments as Windows, each limited to 40 minutes, and the second runs after a
failure of the first. The upload, the artifact name and `evidence-leg.json` stay
the same, so the Safety evidence job still requires one result for every partition.

Per-partition wall times from the step logs of the 18 macOS legs in 49472674681,
49472678100, 49507929699, 49638134342, 49638137428 and 49639271439, with verification
counted in each shard, put shard 1 at 12-19 minutes and shard 2 at 14-20 minutes.
The slowest host (49638134342 .NET 10) needed 24.7 minutes for shard 1. On the three
timed-out legs, shard 2 had reached 16-22 minutes when the limit expired, with one to
three of `internals`, `remaining-regressions` and `remaining` left (2-6 minutes on
those hosts), so it would have needed at most about 29 minutes. A runner test checks
that each workflow job running the partition suite runs it unsharded, or runs every
shard exactly once with otherwise identical arguments, a limit of at most 40 minutes
and the later shards set to run after a failure, and that the jobs which run every
partition are sharded.

## Linux step shards

The Linux x64 .NET 8 job took 39:48 of its 40 minutes in one green run of #3242 (head
4fe76d12c) and exceeded the step limit in the next, CI
[51900006194](https://github.com/litedb-org/LiteDB/actions/runs/51900006194), with no
failed test: every partition ran about 5 % longer and `remaining-regressions` or
`remaining` was still running. ARM64 .NET 8 took 40:38 as a whole job on #3232. The
limit is kept. The x64 and ARM64 jobs and the test job of `publish-release.yml` now run
the same two shards as Windows and macOS, each in a step of 40 minutes. By the step log
of the run that timed out, shard 1 takes about 20 minutes and shard 2 about 21.

## Windows x86 engine complement split

Phase 4's transaction-handle classes land in the `engine` complement. On phase 4
(7f8d105dc), CI [49041626827](https://github.com/litedb-org/LiteDB/actions/runs/49041626827)
job 150860937484 (windows-latest x86 .NET 8) aborted that session at the 300-second
limit after 430 of its 596 cases, none failed; an x86 .NET 10 leg on an earlier phase 4
head hit the same limit. The other x86 legs of that run needed 254 s and 284 s.
On phase 3, the same session took 138-223 s on every x86 leg (CI 49041620946), so the
split starts at phase 4.

The session is split into three slices and a complement, as the shared split above:
each slice is the old `engine` filter AND one list of class prefixes, and the
complement is the old filter AND NOT every prefix. New engine classes still land in
the complement. Test work per new session, from the `TestResults-engine.trx` files of
49041626827 (guards excluded; the aborted leg's later slices are partial):

| Session | Class prefixes (`LiteDB.Tests.Engine.`) | x86 .NET 8 (aborted) | x86 .NET 10 | x86 .NET 9 (2022) | x64 .NET 10 |
| --- | --- | ---: | ---: | ---: | ---: |
| engine-primary-key-delete-fault | PrimaryKeyDeleteFault | 115 s (8/8) | 34 s | 38 s | 29 s |
| engine-primary-key-delete | PrimaryKeyDelete (not Fault) | 31 s (28/46) | 27 s | 108 s | 35 s |
| engine-handles-coordinator | TransactionHandle, Coordinator | 67 s (197/230) | 89 s | 61 s | 61 s |
| engine (complement) | everything else of the old selection | 84 s (195/310) | 104 s | 77 s | 81 s |

The two PrimaryKeyDelete classes vary most between runners (34-115 s and 27-108 s),
so each has its own session; the largest scaled estimate is the aborted leg's
complement at about 134 s.

Coverage disposition: on the phase 4 tree the runner's exhaustive verifier reports
3,363 discovered methods with 0 that are not in exactly one partition, for both the
old 29-session table and the new 32-session table. The old `engine` session had 299
methods; the new sessions hold 2 + 6 + 115 + 176 = 299 of them, the same set, and no
other method changes session. VSTest's own `/TestCaseFilter` selection
(`/ListFullyQualifiedTests`) matches the verifier for each new filter. All four
sessions run in shard 1 (the shard boundary is unchanged), on every modern leg, since
the partition table is shared. The 300-second limit, tests, cases and assertions are
unchanged; each new session adds the two repeated host-guard results.

## macOS Intel shared-process and internals split

Full CI [49284012063](https://github.com/litedb-org/LiteDB/actions/runs/49284012063)
(`handles_qualification=true`, candidate `50137ff1afe7e2affd7cbdbfd25a632a066f52f3`)
aborted two sessions at the 300-second limit on `macos-15-intel`, with no failure.
`shared-process` stopped after 169 cases on .NET 10 and 137 on .NET 9, and `internals`
after 537 of 615 cases on .NET 9. Each aborted session had about 292 s of test work,
and the last result came 0.07 to 3.4 s before the abort. That is capacity, not a stall.
The .NET 8 leg completed `shared-process` (202 cases) in 290.4 s and `internals` in
223.4 s, so neither session has headroom on Intel.

As 5c999400f split `shared`, each slice is the old filter AND one list of class
prefixes, and the complement is the old filter AND NOT every prefix:

| Session | Class prefixes | Methods | Intel work, net8 / net9 estimate (s) |
| --- | --- | ---: | ---: |
| shared-process-truncate | SharedOneFileTruncate | 11 | 64.8 / 98.7 |
| shared-process-storage | SharedStorageProcess, SharedSlotGenerations, SharedOneFileLegacyConversionProcess | 7 | 82.1 / 120.0 |
| shared-process-linger-tenure | SharedLinger, SharedWriterTenure, SharedOneFileBootstrap | 33 | 54.0 / 71.3 |
| shared-process | complement | 39 | 89.6 / 116.3 |
| internals-handles | TransactionHandle | 40 | 84.6 / 107.0 |
| internals-wal | WalCombined, EncryptedWal | 14 | 62.2 / 100.7 |
| internals | complement | 240 | 76.6 / 122.3 |

The net9 estimate uses measured work for the classes the aborted run reached. For the
rest it uses net8 work times the net9/net8 ratio of the classes both runs completed
(1.40 for shared-process, 1.46 for internals).

Proof: the verifier reports 3623 methods, 0 not in exactly one partition, for both
the old 33 sessions and the new 38. Old shared-process has 90 methods (11 + 7 + 33 + 39);
old internals has 294 (40 + 14 + 240). No other method changes session, and VSTest's
`/TestCaseFilter` selection matches each new filter. The guards run in every session,
because the runner adds `TestHost_Tests` to each filter. The new slices sit next to
their complements, so the Windows shard boundary (`shared-maintenance-crash-death`)
still splits the same tests. The timing fixture
[p5-intel-process-internals-capacity.json](../.github/scripts/fixtures/p5-intel-process-internals-capacity.json)
holds this run's class aggregates. The capacity test fails on the old table (six
samples over 180 s) and passes on the new one. No timeout, test or assertion changes.

## Windows x86 mvcc and internals split

On phase 4 (5dabb709b), PR CI [49684883528](https://github.com/litedb-org/LiteDB/actions/runs/49684883528)
job 153059606856 (windows-2022 x86 .NET 10) aborted `mvcc` after 317 of 403 cases
(4 m 52 s) and `internals` after 431 of 453 (4 m 48 s) at the 300-second session limit,
with no failure. On that host, `MvccReclamationProcess_Tests` alone needed 191 s
(21-58 s on every other leg). Every other x86 leg of phases 2-4 already needed
134-200 s for one of the two sessions (CI 49507922142, 49472674681, 49507929699).
The evidence is from phase 4; phases 1-3 have the same 56 mvcc methods and 253 internals
methods (phase 4 adds 40 TransactionHandle ones), so there the split is preventive.

Each session is split as before. Each slice is the old filter AND a class or method
prefix, and each complement is the old filter AND NOT those prefixes, so new classes
still land in the complement:

| Session | Selection | Largest x86 test work (s) |
| --- | --- | ---: |
| mvcc-killed-reclaimer | `MvccReclamationProcess_Tests.KilledReclaimerCannotInvalidateLiveReaderOrReusedSlotRecovery` | 151 (the aborted host; others 26-49) |
| mvcc-process | the rest of `MvccReclamationProcess_Tests` and `MvccSharedProcess_Tests` | 75 |
| mvcc (complement) | every other `LiteDB.Internals.Mvcc` class | 95 (aborted host: 71 measured, about 140 estimated) |
| internals-wal | `WalCombined*`, `EncryptedWal*` | 90 |
| internals (complement) | every other internals class outside Shared and Mvcc | 144 (aborted host: 107 measured) |

Phase 4 adds `internals-handles` (`TransactionHandle*`, 90 s on the aborted host),
with the same filters that phase 5 uses. Test work comes from the TRX files of all x86
legs of the four runs above, guards excluded.
On phase 4 the verifier reports 3,380 methods with 0 problems for the old and new tables,
and old `internals` 293 = 40 + 14 + 239.
[test_ci_partition_capacity.py](../.github/scripts/test_ci_partition_capacity.py) checks the
retained phase 4 x86 timings
([p4-x86-mvcc-internals-capacity.json](../.github/scripts/fixtures/p4-x86-mvcc-internals-capacity.json)):
each class has exactly one owner, a slice of its old partition, and every new session
stays at or below 180 s. The old table fails that check, with 189-293 s.

Coverage disposition: the runner's exhaustive verifier and an independent matcher over
`/ListFullyQualifiedTests` both report 0 methods not in exactly one partition, for both the
old and the new table on every phase (phase 1: 2,775 methods; old `mvcc` 56 = 1 + 6 + 49 and
old `internals` 253 = 14 + 239). No other method changes session. VSTest's own
`/TestCaseFilter` selection matches the verifier for each new filter and includes
`TestHost_Tests`, so each new session still runs the runtime and hook guards. The new
sessions run in shard 2 next to the old ones. The 300-second limit, tests, cases and
assertions are unchanged.

From phase 3 on, the runner gives every session whose filter contains `Shared` the
120-second per-test blame hang timeout instead of 240 s. The `mvcc-process` and `mvcc`
filters name `MvccSharedProcess_Tests`, so those two sessions now use 120 s, where the
old `mvcc` session used 240 s. `mvcc-killed-reclaimer` keeps 240 s, and the internals
sessions already used 120 s. The longest single cases in 143 hosted mvcc TRX files
(CI 49507922142, 49472674681, 49507929699, 49684883528 and Full CI 49718261176) are
24.1 s in `mvcc-process` and 13.5 s in `mvcc`, both on the slow windows-2022 x86 leg, and
28.3 s in `mvcc-killed-reclaimer`. A case that stalls for 120 s still fails, with a dump.

## engine-shared and query split (Windows 300-second aborts)

Two sessions aborted at the 300-second limit with no failed case, and their
reruns passed:

- `engine-shared`, windows-latest x64 .NET 10, run
  [50546314481](https://github.com/litedb-org/LiteDB/actions/runs/50546314481)
  attempt 1 (v6 phase 3): 554 of 595 cases passed in 4 m 57 s. The same leg
  usually takes 150-190 s; this runner was about 2.2 times slower.
- `query`, windows-latest x86 .NET 8, run
  [50529438872](https://github.com/litedb-org/LiteDB/actions/runs/50529438872)
  attempt 1 (v6 stack): 446 of 1,025 cases passed in 4 m 57 s. Its other sessions
  ran at normal speed, so the stall was inside `query`.

Downloaded TRX from all twelve Windows legs of nine recent runs (108 legs:
dev 50437162322, v6 phase PR runs 50546312004, 50546313608, 50546314481,
50546314345, 50546313921, and stack runs 50412809418, 50425233107, 50529438872).
The old sessions' test-duration sums reach 251.9 s for `engine-shared` (median
138.1 s) and 254.4 s for `query` (median 123.8 s). Dev's 23 new vector cases
(#3178) put the slowest regular x86 `query` session at 176 s. The 254.4 s
`query` session includes one `SetUnionSemantics_Tests` case that took 67 s
(median 3.3 s).

Each new slice is the old filter AND a list of class or method prefixes. Each
complement keeps the old filter AND NOT every prefix, so the slices together
select exactly the old set, and future classes fall into the complement. Sums
regrouped from the same 108 legs, excluding the two TestHost guards:

| Session | Selects | Max | p90 | Median |
| --- | --- | ---: | ---: | ---: |
| `engine-shared-writer` | SharedConcurrentOpen, SharedWriterPressure, SharedCheckpointRationing, SharedWriterWatchdog, SharedRetryWriterRelease, SharedOrdinaryOpen, SharedWriterIntent, SharedLazyCheckpoint | 101.9 s | 58.6 s | 47.8 s |
| `engine-shared-teardown` | SharedSelfCloseCallback, SharedTeardownOverlap, SharedAbandonedReader, SharedReaderModel, SharedTransactionEndRace, SharedReaderCleanupCycles, SharedPeerCallback, SharedPeerReaderCallback, SharedPeerCloseCallback | 74.5 s | 62.1 s | 46.3 s |
| `engine-shared` (complement) | every other engine Shared class | 85.5 s | 59.4 s | 45.1 s |
| `query-vector-stress` | VectorIndex_Tests `Review2_*` and `Fuzz_sized_*` | 90.1 s | 57.7 s | 41.6 s |
| `query-vector` | the rest of VectorIndex_Tests, nested classes included | 63.5 s | 55.5 s | 46.4 s |
| `query-range` | RangeUnion*, BooleanRange*, ExactNumericScanParity | 53.6 s | 13.9 s | 10.2 s |
| `query` (complement) | every other query class | 93.0 s | 32.3 s | 24.2 s |

The largest new session is 101.9 s, so it fits within 300 s even on a runner
2.2 times slower than that leg (224 s). Each extra session adds about 2-3 s of
host start-up; the five new sessions add about 15 s to a leg, against a 40-minute
step whose slowest observed run took 1,809 s. One case that stalls past 300 s on
its own would still abort its session.

Unchanged: the 300-second session limit, every step limit, and the per-test hang
timeout wherever a branch picks it from the filter. Every `engine-shared` slice
still contains `Shared`; no `query` slice does. `vector-mutation-counts` and
`query-not-equal` keep their filters. Coverage proof on dev and every v6 phase
head: the runner's `-VerifyPartitions` reports 0 methods outside exactly one
partition for both the old and the new tables, and a VSTest `/TestCaseFilter`
listing of each new session equals the matcher's set plus the runtime guards.

## Issues and regressions on the v6 stack (2027-01-02)

The Windows x64 .NET 10 leg of run 53232204922 aborted `issues` at the 300 s limit:
2,391 cases had passed in 4 m 56 s, the last ones at normal speed. The tests of several
fixes had added up in one session. `remaining-regressions` took 229 s in the same leg.
Sums of the TRX durations of that leg (one leg only; `issues` stopped before its end):

| Session | Selects | Sum |
| --- | --- | ---: |
| `issues-errors` | Issue2803*, Issue3047* | about 130 s |
| `issues-commit` | Issue3208*, Issue3289* | about 75 s |
| `issues` (complement) | every other issue class | about 90 s |
| `regressions-foreign-wal` | ForeignWal_Tests | 99 s |
| `remaining-regressions` (complement) | every other regression class | 128 s |

Each new slice is the old filter AND a list of class prefixes, and each complement the old
filter AND NOT every prefix, so together they select exactly the old set.
## FileStorage split (Windows 300-second abort)

`remaining` aborted at the 300-second limit with no failed case on windows-latest
x64 .NET 10, run [51903711622](https://github.com/litedb-org/LiteDB/actions/runs/51903711622):
1,636 of about 2,120 cases passed in 4 m 59 s. The FileStorage classes, which open
a new database for every point where code of the caller can interfere, took 166 s of
it. The same session took 149 s on macOS. Durations from that one Windows leg:

| Session | Selects | Sum |
| --- | --- | ---: |
| `storage-caller-code` | StorageCallerCode_Tests | 86 s |
| `storage` | every other class whose name starts with Storage in LiteDB.Tests.Database | 80 s |
| `remaining` (complement) | the rest; about 480 cases had not run yet | 133 s |

The slowest cases (20 s of the 30-second limit of a case) are split into one case
per hook. Every session keeps the 300-second limit.

## engine-migration split (Windows 300-second abort)

`engine` aborted at the 300-second limit on windows-latest x64 .NET 10, run
[51876141793](https://github.com/litedb-org/LiteDB/actions/runs/51876141793), with no
failed case: 413 cases had passed in 298 s, and at least five classes had not run. The
index migration tests of #3191 and the date tests of #1776 took 163 s of it. Without
the #3191 tests the same leg took 206 s in the run of PR #3240, 86 s of them date tests.

`engine-migration` is the old filter AND the class prefixes `ComputedIndex` and
`RepeatedLocalHour`; `engine` keeps the old filter AND NOT either, so future classes fall
into `engine`. The aborted run would have given about 163 s and 135 s plus the classes
that had not run. `-VerifyPartitions` reports 2,916 methods, 0 outside exactly one
partition. Tests with `shared` in their name stay in `engine-shared`, as before.
Every session keeps its 300-second limit.

## Damaged 5.x files (#2953, #2854)

The `Issue2953_*` and `Issue2854_*` tests open and rebuild many damaged files. On
Linux x64 / .NET 8 with four busy cores they took 97 to 131 s, and the other issue
tests 130 s. Together they would come close to the 180-second target on Windows, so
`issues-damage` runs them in a session of its own and `issues` keeps the rest. New
issue classes fall into `issues`. Windows timings are not measured yet.

## engine-dates split (Windows 300-second abort)

`engine`, windows-latest x64 .NET 10, job
[160333201940](https://github.com/litedb-org/LiteDB/actions/runs/51857441170/job/160333201940) aborted
at the 300-second limit with 421 cases passed and none failed. In the previous run of the same pull request
the session took 239 s, 139 s of them in `RepeatedLocalHour_Tests`. That class is now the session
`engine-dates`, split off `engine-migration` above, which keeps `ComputedIndex`. On .NET Framework the same class took 664 s of the
2,028 s run, mostly in an assertion that compared arrays of bytes; it now compares text.

## Three step shards (v6 with dev)

With the tests of `dev` the partitions need about 70 minutes on windows-latest x64. In Full CI
[53309091578](https://github.com/litedb-org/LiteDB/actions/runs/53309091578) the first shard reached the
40-minute step limit on windows-latest x64 .NET 9 and on windows-2022 x64 .NET 8, x64 .NET 9 and x86 .NET 8
while its last partitions were still passing; the legs that finished needed 37 to 39 minutes. The limit is
kept. All sharded jobs (Windows, macOS, Linux x64, ARM64 and `publish-release.yml`) now run three steps, and
every later step runs after a failure of the one before. The shards start at `issues`, `engine-files` and
`shared`. By the step logs of that run they take about 24, 24 and 18 minutes on windows-latest x64 .NET 9,
and 25, 16 and 20 on windows-2022 x86 .NET 8. This replaces the boundary described in the sections above.

Four sessions of the same run came close to their 300-second limit on Windows x86. Each is split by class
prefix; the complement keeps the old filter AND NOT the prefixes, so new classes fall into it:

| Session | Before, longest | New session | Selects | Sum of its cases |
| --- | ---: | --- | --- | ---: |
| `engine` | 287 s | `engine-files` | StreamFullDisk*, LegacyConversionOpenReader*, TimeoutAfterWalRestore* | 123-134 s |
| `remaining` | 263 s | `expressions` | `LiteDB.Tests.Expressions.` | up to about 90 s |
| `issues-damage` | 250 s | `issues-damage-rebuild` | Issue2953_Rebuild*, Issue2953_Reports* | 60-71 s |
| `internals` | 231 s | `internals-failed-sync` | FailedSync* | 70-85 s |

No test, case, assertion or time limit changes.
