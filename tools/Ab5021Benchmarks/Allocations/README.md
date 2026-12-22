# Allocation report

Bytes allocated per operation for LiteDB 5.0.21 and a v6 library, across the three API
paths (`BsonDocument`, runtime-mapped `GetCollection<T>`, generated `GetGeneratedCollection<T>`)
and three entity shapes. Optionally attributes each scenario's allocations to types, call sites
and phases from EventPipe traces. Report-only: there are no thresholds, and the workflow is never
a required check. Use it before and after an allocation change.

Run it only on GitHub Actions. The programs refuse to measure outside Actions; `--smoke` runs
every scenario once with tiny sizes as a functional check and prints no numbers.

## Running on CI

`.github/workflows/allocation-report.yml` (`workflow_dispatch`; on the fork, a push to a branch
matching `v6/wip-perf-alloc*` also runs it, which registers the workflow for dispatch):

```sh
# measure the workflow branch's library
gh workflow run allocation-report.yml -R JKamsker/LiteDB --ref <harness branch>
# same-job before/after: both libraries built from pinned SHAs, harness from the workflow ref
gh workflow run allocation-report.yml -R JKamsker/LiteDB --ref <harness branch> \
  -f candidate_repository=litedb-org/LiteDB -f baseline_ref=<before SHA> -f candidate_ref=<after SHA>
# subset, no traces
gh workflow run allocation-report.yml -R JKamsker/LiteDB --ref <harness branch> -f filter='generated/small/' -f trace=false
```

Each job (ubuntu-24.04; net8.0 and net10.0) builds production libraries (Release,
`TestingEnabled=false`). The v6 build takes the library and `LiteDB.SourceGenerator` from the same
checkout. It runs two fresh processes per library in alternating order, then (by default) one
traced process per library, and uploads `allocation-report-<framework>` with raw JSON, logs,
`report/allocations.md`, `report/allocations.csv` and `results/attribution-*.json`. The Markdown
is also the job summary.

## What is measured

- Direct connection, ordinal invariant collation, no encryption. v6 uses `DurableCommits=false`
  (owner decision D-12: compare like with like).
- Each scenario: one warmup execution, then three measured windows. Before each window a full
  collection removes inherited garbage, then a forced blocking gen0 collection retires every
  allocation context, so the thread counter is exact (litedb-org/LiteDB#3159).
- Reported value: `GC.GetTotalAllocatedBytes(precise: true)` delta per operation, median over the
  six windows (two processes × three). This includes background threads (5.0.21 writes its log
  on a worker thread). The CSV also has the measuring thread's own bytes and the min/max.
- `DOTNET_TieredCompilation=0`: optimized code from the first call. Tier-0 code keeps boxes and
  allocations that the optimizing JIT removes, which would make the first windows differ.
- Entities and documents are built in the untimed preparation, so the `doc` rows are the engine
  and BSON cost of an operation and the typed rows add their mapping cost (`mapped - doc` and
  `generated - doc` estimate the mapping share). LINQ lambdas are built inside the window, as
  in user code, so typed query rows include expression-tree construction and translation.
- Timing (`msPerOp` in the CSV) is recorded for same-job comparisons only.

Entities (`Shared/Entities.cs`): `small` (3 ints + 96-char string, like the Phase 1 gate),
`medium` (14 scalar fields of 11 kinds, enum stored as string), `heavy` (1000-char body,
`List<string>` ×8, `string[]` ×6, nested `Dictionary<string, object>`). All stay inside the
generator's supported subset, so mapped and generated store the same documents.

Scenarios (`Shared/ReadScenarios.cs`, `Shared/WriteScenarios.cs`): writes on an empty indexed
collection (`insert_single`, `update_single`, `upsert_single`, `delete_single` with one auto-commit
transaction each; `insert_bulk`, `update_bulk` with 1000 documents in one explicit transaction).
Reads on a 10,000-document collection with a unique index on `Key`: `find_by_id`,
`query_index_eq`, `exists_index_eq`, `scan_filter_1pct` (unindexed `Value >= 990`), `scan_all`,
`count_filter`, `projection_range` (100-key index range, scalar projection), `order_by_top10`
(unindexed sort). The small `doc` group adds `sql_find_by_id`, `tx_empty` (BeginTrans/Commit),
and on v6 `tx_handle_empty` and `tx_handle_find_by_id` (`BeginTransaction`). Every scenario
checks its results.

## Attribution

Trace mode (`--trace <dir> --runs 0`) wraps one more execution of each scenario in an in-process
EventPipe session (`Shared/Measurement.cs`) with stacks for `AllocationTick` and
`GCSampledObjectAllocationHigh`. The runtime emits sampled allocations only when that keyword is
on at process start, so the workflow also starts a process-wide session through
`DOTNET_EnableEventPipe` (its file carries the type names). Tracing slows every allocation; the
traced process is never used for the byte counts.

`Analyzer/` (TraceEvent) reports per scenario: bytes and objects by type, by phase and by call
site (innermost LiteDB frame and its LiteDB caller). Phases (`Analyzer/Phases.cs`): `mapping`,
`linq`, `expression`, `bson-codec` (page bytes ↔ document), `query` (pipeline, index lookups,
sort), `engine` (transactions, snapshots, pages, index maintenance, WAL), `client`. BSON object
model frames are neutral: a `BsonValue` built by the mapper counts as mapping. Sampled weights
are bucketed per type, so a type allocated at two sites is credited to the busier one; the
coarser AllocationTick table (`byTickSite`) is unbiased. Object counts come from the sampled
buckets and are approximate (within one bucket per type).

## Local validation (no measurements)

```sh
dotnet build tools/Ab5021Benchmarks/Allocations/V5/AllocV5.csproj -c Release -f net8.0 -p:TestingEnabled=false -p:GitVersionEnabled=false
dotnet build tools/Ab5021Benchmarks/Allocations/V6/AllocV6.csproj -c Release -f net8.0 -p:TestingEnabled=false -p:GitVersionEnabled=false
dotnet tools/Ab5021Benchmarks/Allocations/V6/bin/Release/net8.0/AllocV6.dll --smoke
```
