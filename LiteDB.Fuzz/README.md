# LiteDB fuzz runner

`LiteDB.Fuzz` is the deterministic runner for the fuzzing work tracked by
issues #2946 and #2947. It is separate from xUnit so a normal test invocation
stays bounded while the same targets can run for minutes, hours, or days.
The complete review-finding-to-oracle map is in [REVIEW-AUDIT.md](REVIEW-AUDIT.md).

## Quick start

```bash
dotnet build LiteDB.Fuzz/LiteDB.Fuzz.csproj -c Release -p:TestingEnabled=true
dotnet run --project LiteDB.Fuzz -c Release -f net8.0 --no-build -- --list
dotnet run --project LiteDB.Fuzz -c Release -f net8.0 --no-build -- \
  --target query,transaction,page --seed 2947 --count 100 \
  --artifact-dir artifacts_temp/fuzz
```

Every run writes `run.json`, `summary.md`, `trace.jsonl`, `input.bin`,
`input-offsets.bin`, `steps.bin` (the started-step count, kept by a killed child), `replay.json` and `markers.json`; targets that apply the
invariant oracles also write `outcomes.jsonl`, `connection-clean.jsonl`,
`quiescent.jsonl` and `faults.jsonl` (see
[Invariant oracles](#invariant-oracles) and [Reachability markers](#reachability-markers)).

Successful duration-bound epochs are compacted as soon as their isolated process
exits, not at campaign end: their novelty and coverage are merged into the retained
corpora first, then `input.bin`, input offsets, `trace.jsonl`, `coverage.xml`, the
merged `interesting.jsonl`, the passed oracle evidence files (`outcomes.jsonl`,
`connection-clean.jsonl`, `quiescent.jsonl`, `faults.jsonl`) and database files are
removed. Run metadata, input/trace hashes, the seed replay, the merged novelty corpus,
coverage novelty and `markers.json` stay; the seed
replay regenerates everything else (thread-scheduled oracle records only approximately). `retention.json`
records the applied policy and byte count. Failed, crashed, and hung runs always
retain their exact recorded input, trace and database state (including `state-*`
copies of registered databases, which passing runs no longer make).

Targets that create a database per step use `FuzzContext.StepFile`: the previous
step's database and its `-log`/`-tmp`/`-backup` companions are deleted when the next
step starts, so a failing step keeps its own files while a long run holds one step's.

`--max-artifact-mb` (default 512, `0` disables) bounds the whole artifact root,
including every run that is still writing (#3032). Each active run has a scratch
allowance of the budget divided by the process slots for the databases its steps work
on; everything retained plus every active run's bytes beyond that allowance must fit the
budget, so between two polls (every two seconds) the root holds about the budget, one
allowance per slot and whatever the runs wrote since the last poll. Before each epoch the
runner stops scheduling further epochs for that target/worker once the
bytes that stay reach the budget (`ARTIFACT BUDGET ... reached`); bytes of runs that are
still writing do not count there, as their own polls stop them. While runs execute,
an overflow stops the largest active run first, one at a time. If its own excess caused
the overflow, its databases are dropped and it fails as `ARTIFACT_BUDGET_<TARGET>` with
its replay input, so an artifact regression is fixed rather than silently filling the
disk; otherwise retained evidence filled the root, and the run is discarded and reported
as budget-stopped. A count-bound run that passes keeps its files, so it is judged once more
after it ends, also while another run is being stopped. Replays and corpus cases are not
budgeted, but their bytes count toward the root.
Novel state signatures and their replayable seeds are retained in
`interesting.jsonl`; the parent runner deduplicates them across isolated target
processes into `interesting-corpus.jsonl`. Existing entries are preserved and
replayed automatically on the next campaign using the same artifact root, so
new semantic coverage feeds future runs rather than being report-only. Only the
entries a campaign replays are kept (the strongest per target/seed, at most eight per
target), and input prefixes no longer referenced are deleted. Retained
entries keep the longest interesting prefix for each target/seed together with
duration mode, exact recorded input prefix, and input/trace hashes. A prefix ends where
the step after the retained ones starts; draws a target makes after its step loop (the
vector target's final validation) continue the recorded xorshift chain on replay and are
counted as `inputTailWords` in `run.json` (#3172). Running out inside a step still fails. Targets with persistent state also
preserve database/WAL files. Replay a failure
without remembering the original command:

```bash
dotnet run --project LiteDB.Fuzz -c Release -f net8.0 --no-build -- \
  --replay artifacts_temp/fuzz/<run>/replay.json \
  --artifact-dir artifacts_temp/fuzz-replay
```

Common options are `--target`, `--seed`, `--count`, `--duration`, `--workers`,
`--artifact-dir`, `--replay`, and `--coverage-guided`. A duration such as `20m`, `3h`, or `2d`
is a total wall-clock budget shared across the selected target/worker shards; it
does not multiply by the number of processes. It includes the corpus replay: with a duration,
the permanent and retained corpus cases replay first, the shards share what is left, and every shard
ends at the campaign deadline. Without it, count is the exact case/operation bound.
Workers are deterministic seed shards (`seed + worker * 1,000,003`).
Long shards are split into fresh-process epochs (30 seconds by default, configurable
with `--epoch-duration`) whose seeds include the epoch. This bounds replay time and
varies configuration inside one campaign. Every epoch resets LiteDB's static caches.
Fuzz-owned randomness is recorded in `input.bin` as a stream of little-endian 32-bit
words, one per draw (`NextBytes` draws one word per byte); replay consumes that data
instead of regenerating it. New recordings use the compact version 2 encoding of
`FuzzInputFormat`: a magic header and xorshift32 run records (first word, word count),
so a generated run's file stays a few bytes however much bulk data it drew. Version 1
files (raw words, no header) remain readable. Offsets in `input-offsets.bin` and the
input SHA-256 are defined on the decoded word stream, so they equal the values a
version 1 recording of the same draws has, and existing corpus pins still apply.
`input-offsets.bin` holds one little-endian 64-bit offset per step (entry `i` is where
step `i + 1` starts); older artifacts have the same data as `input-offsets.jsonl`, which
is still read. Operation offsets make the stream usable by deletion/mutation reducers
and external engines such as SharpFuzz.
Permanent corpus entries pin both input and trace SHA-256 hashes, so generator
changes cannot silently change a regression.
Retained interesting cases pin both hashes too. A change that alters what a target traces for the
same recorded input (an engine I/O event count, say) is declared in `Corpus/generation-contracts.json`
with the targets it affects, its reason and its decision ([generation contracts](../docs/fuzz-generation-contracts.md)).
A retained case of a listed target recorded under an older contract then replays once without its
trace pin; its input pin and every oracle still apply, and only a passing replay is re-pinned to the
trace it produced (the old hash stays in `PreviousTraceHashes`, every re-pin is listed in
`interesting-corpus-repinned.jsonl` and the run summary). Any other drift still fails, and permanent
`regressions.json` pins are only ever re-pinned by hand.
Duration failures store their actual executed prefix and duration-mode metadata,
so replay does not silently fall back to the default count. Invariant failures
also carry stable call-site IDs; prefix minimization accepts only the same ID.
The failure path flushes its random-input recording before spawning minimizer
children, so their replay includes the final words of the failing step.
The parent watches a heartbeat updated by `Next()`. Ninety seconds without progress
is recorded as a stable `HANG_*` failure after attempting a process dump (`hang.dmp`, a
`dotnet-dump --type Mini` dump under an artifact budget: every thread's managed stack and
lock owners in ~10 MB, as a full dump of ~460 MB alone filled the budget, #3032; a `--replay`
run, which has no budget, takes a full dump, and `--hang-dump-type` chooses explicitly); hard exits
also receive parent-written `run.json`, stderr/stdout, and replay metadata.
The original failure artifacts are written before minimization begins. Every
minimization prefix has its own 30-second bound (configurable with
`--minimization-timeout`), and minimization pulses the parent heartbeat without
being allowed to replace the original failure ID.
`--determinism-check` replays recorded bytes and compares trace hashes.

Nightly and campaign runs add `--coverage-guided`. The runner collects actual
LiteDB IL-range execution coverage for each isolated seed, writes the raw XML
beside that run, and retains a seed only when it adds a previously unseen engine
range. `coverage-signatures.txt` and `coverage-corpus.jsonl` persist that feedback;
using the same artifact root automatically replays the retained coverage corpus.

## Invariant oracles

`FuzzOracles` (probe logic in `LiteDB.Tests/Safety`, shared with xUnit) adds
invariants every target should apply after its operations and closes. Each violation
is a `FuzzFailureException` with a stable id, so replay, minimization and finding
classification work as for any other failure. None of them consumes fuzz randomness
or writes `trace.jsonl`, so pinned corpus hashes do not change.

| Oracle | Invariant | Failure id |
| --- | --- | --- |
| `context.Deadline(op, call, dimension, declared)` | the call, run inline on the caller's thread, completes or throws within the deadline its scenario declares (default for lock-bound operations: max(3 x TIMEOUT, 15 s); bulk, rebuild and callback operations declare their own; always kept 5 s below `--hang-timeout`). No other activity refreshes it. A harness bound, not an API guarantee | `DEADLINE_<TARGET>_<OP>` |
| `context.ConnectionClean(connection)` | after each dispose: what that connection owned (cores, pins, mutex ownership, admitted calls, its owner thread) is released; leased readers may carry their lease | `CONNECTION_CLEAN_<TARGET>_<KIND>` |
| `context.Quiescent(path)` | only at scenario end, after every participant stopped: no `LiteDB *` thread after the owner thread's idle limit plus two polls, no handle to the file or its companions, the Shared mutex and turnstile free, no live reader lease, no `-tmp` scratch | `QUIESCENT_<TARGET>_<KIND>` |
| `context.ScratchLive(path, point)` | while a reader whose sort spilled is live, its scratch file exists | `SCRATCH_LIVE_<TARGET>` |
| `context.Ownership(db, point)` | a Shared core that requires writer exclusion and is active or still tearing down keeps the writer mutex; releasing the mutex implies that core's teardown completed (also latched at every release once `context.Oracles.WatchOwnership()` runs) | `OWNERSHIP_<TARGET>_<KIND>` |
| `context.Durable(ledger, reopened, point)` | acknowledged effects survive close and cold reopen; known-aborted effects stay absent | `DURABLE_<TARGET>_<KIND>` |
| `context.FaultReached(fault, injected, required)` | an injected fault the scenario requires actually fired | `FAULT_NOT_REACHED_<TARGET>_<FAULT>` |
| `context.FaultDisposed(op, injected, declared, thrown, ...)` | the call disposed of a fired fault as its path declares: propagated, returned as a failure list, recorded as a cleanup error, retried, suppressed preserving the primary error, or discarded (upstream `Dispose` discards) | `FAULT_DISPOSED_<TARGET>_<OP>_<OBSERVED>` |

`Deadline` writes one `outcomes.jsonl` line per call (`op`, `dimension`, `outcome`
`ok|threw|refused|hang`, exception type, LiteDB error code, elapsed ms; `refused`
means a documented refusal marker fired on that thread). An operation that never
returns makes a watchdog write `deadline-failure.json` (every in-flight operation on
every thread and, when the repository's `dotnet-dump` tool is restored, managed
stacks), record the run through the ordinary failure path and exit the child with
code 3; minimization accepts only the same `DEADLINE_*` id. `ConnectionClean`,
`Quiescent` and the fault oracles write `connection-clean.jsonl`, `quiescent.jsonl`
and `faults.jsonl`. Thread names and open handles are read from `/proc` on Linux;
Windows checks handles with an exclusive open, and checks a platform cannot perform
are listed under `gaps`. Injected faults use one of two models: *fail inside* (the
action runs, then throws) or *skip* (the throw replaces the action). A target that
cannot apply an oracle (for example Ownership in a Direct-mode target) says why in a
remark. `oracle-selftest` and `LiteDB.Fuzz.Tests` feed each oracle a deliberately
broken state; the `oracle-deadline-selftest` target (selectable only by name) stalls
one actor while another keeps progressing.

## Reachability markers

A marker is a TESTING-only `Reachability.Sometimes("<family>:<name>")` that counts how
often a situation occurred: `fault-point` (derived for every registered fault hook
site), `maintenance` (close, rebuild, fatal error or checkpoint overlapping other
work), `refusal` (a documented refusal path), `api` (a public member driven by a
target) and `situation` (what a target exists to reach). Each run writes the counts to
`markers.json`, and [`.github/safety/markers.json`](../.github/safety/markers.json)
registers every marker with the files whose change declares it, the targets or tests
that reach it, and its gate.

```bash
python .github/scripts/check_reachability.py                       # registry vs code
python .github/scripts/check_reachability.py --base origin/dev \
  --runs artifacts_temp/fuzz --output artifacts_temp/reachability.json
```

The second form lists every marker with its hit count and the never-hit ones, and
fails when a marker declared by the diff (a changed registry entry or path, an added
fault point, or an added/changed public API member, which needs an `api:` marker) was
never hit. The Fuzz workflow runs it on all smoke legs' `markers.json` files; the
always-run Oracle smoke job of the build-and-test workflow runs the oracle self-tests
and the wired targets at a small count, so the required Safety evidence check sees
oracle evidence even when the path-filtered Fuzz workflow does not run.

## Targets

| Target | Oracle / invariant |
| --- | --- |
| `query` | independent Boolean tree vs unindexed, indexed, and cached SQL execution |
| `linq-cache` | cached vs direct translation, CLR scalar evaluation, concurrent shared mapper |
| `transaction` | independent multi-collection committed/pending state model |
| `wal` | generated multi-transaction recovery with event-indexed I/O failures and partial writes |
| `checksum-page` | independent CRC32C, random bit damage, CRC-valid unknown markers/identities/coverage, Mixed legacy boundaries |
| `checksum-wal` | 14 frame/confirmation mutations, stale salt, lost confirmation, and exact committed-prefix recovery |
| `checksum-migration` | v8/v9 plain/encrypted dirty-WAL cutover, byte preservation, random CRUD/rollback and fixed boundary |
| `checksum-crash` | volatile/durable devices, torn writes across cutover/checkpoint, interrupted repair and exact document/index models |
| `mvcc-retirement` | witness publication, retired-slot reuse, repeated repair and pinned-snapshot payload/index oracles |
| `mvcc-checkpoint` | full checkpoint from a published v13 root, salt rotation, lost/torn writes, failed syncs and twice-interrupted repair |
| `page` | slot payload model plus page/footer/accounting/overlap invariants |
| `index` | scalar, multikey, unique, ordering, and key-moving update checks |
| `shared` | default Shared child processes, acknowledged ledgers, owner death; exclusive admission for mapped clear cuts |
| `shared-legacy` | explicit legacy Shared, all26 owner-death cuts with original concurrent peer admission |
| `bson` | contiguous vs fragmented reader/writer round trips and mutations |
| `parser` | fresh vs cached SQL/expression parsing, binding, malformed errors |
| `mapper` | supported CLR shape round trips, source-generated against runtime mapping, and cyclic failure isolation |
| `storage` | exact byte/metadata model across upload, streaming, delete, rollback |
| `rebuild` | logical snapshots across rebuild, encryption, collation, corruption probes |
| `rebuild-transition` | injected failures at every backup/install transition with complete-state recovery |
| `vector` | deterministic graph churn with live/unique/score/order checks |
| `sort` | reference full sort vs disk sort and Top-N/offset/limit |
| `value` | comparison algebra, JSON, tokenizer, ObjectId, auto-id, connection strings |
| `integrity` | known structural mutations that must be rejected by the raw page-graph oracle |
| `snapshot` | process-isolated cursor snapshots while writers commit and reuse WAL/pages |
| `threaded-snapshot` | barrier-forced same-process writer/checkpoint overlap with multiple live snapshots |
| `concurrent` | one-database multithreaded commits, unique contention, cursors, checkpoint, and rebuild |
| `transaction-gate` | modeled reader counts, retired owners, foreign releases, and exclusive admission |
| `cursor-handoff` | retired-thread cursor snapshots, independent foreign transactions, and overlapping checkpoints |
| `conflict` | barrier-forced writer/schema/drop/storage/rebuild conflicts with acknowledged-state checks |
| `power-loss` | volatile/durable device model cut at every internal WAL/checkpoint phase |
| `recovery` | dirty-WAL recovery interrupted again by transient and persistent I/O failures |
| `chaos` | combined CRUD/bulk/index/transaction/SQL/storage/rebuild/reopen/auto-checkpoint model |
| `boundary` | exact slots, keys, document/page limits, transaction limits, headers, and nesting |
| `read-only` | byte-identical data/WAL across generated read and read-only workloads; a 5.0.21 file stays unchanged while its first write waits for an open result, which returns every row |
| `sql-dml` | SQL DML/DDL/transaction/pragma differential against equivalent API state |
| `compatibility` | v4 plain/encrypted upgrade plus dirty WAL, index, storage, and read-only states |
| `api-boundary` | auto IDs, typed storage IDs, names (incl. filling the header's collection-name space: documented refusal, usable/intact database, space freed by a drop), JSON, pragmas, system collections, and dates |
| `storage-failure` | throwing user streams, typed IDs, open-reader overwrite, and random seeks |
| `pressure` | observed cache eviction under tiny auto-checkpoints and pinned readers |
| `malformed-file` | grammar-aware header/page/WAL corruption and truncation contracts |
| `oracle-selftest` | controlled bad states that every core invariant family and the quiescence, durability and fault-disposition oracles must reject |
| `compact-crash` | torn v11/v12 promotion, schema/document WAL commits and checkpoints, full payload/index recovery |
| `compact-codec` | generated schemas/values/projections plus structural compact-payload mutations |
| `compact-storage` | Auto/Legacy promotion, mixed CRUD, transactions, reopen, rebuild, encryption, and raw integrity |
| `compact-power-loss` | v8/v9 promotion with torn headers/journals, repeated recovery cuts, read-only recovery, and atomic compact transactions |

Persistent targets checkpoint and invoke an independent raw-file walker. It
checks page accounting and ownership, empty/data/index free lists, data chains,
skip-list reachability/order/uniqueness, vector graph links, primary keys, and
secondary keys independently re-evaluated from each document. The same oracle
handles preallocated and encrypted files. Its mutation suite covers structural,
semantic-index, data-chain, ownership, and vector-link corruption, and its
checked-in legacy corpus exercises v8 databases created before the current
engine. Targets also record interesting-path counters and enforce minimum
coverage once a run is large enough for the threshold to be meaningful.

Important internal events are proved rather than inferred. Crash markers are
durably written by the crashing child, and test-only observers count actual
sort spills and cache evictions. Those observers and all failure-injection
hooks are compiled only for `DEBUG` or `TestingEnabled=true`; production builds
contain neither the fields nor the calls. `oracle-selftest` mutation-tests the
acknowledged-state, crash-marker, cache A-B-A, uniqueness, secondary-order,
snapshot, and vector-score invariant families with deliberately bad results.

The shared-process target kills children at API boundaries and at test-only
internal WAL/checkpoint gates: page and confirmation writes, durable flush,
transaction confirmation, checkpoint page copies, data flush, and WAL clear.
Default mapped WAL-clear cuts start peers only after the crash worker exits,
because WAL truncation requires exclusive mapping ownership; all other cuts
retain concurrent peer admission. `shared-legacy` explicitly opts out and retains
the original concurrent admission schedule for all26cuts. Both require the
configured durable crash marker and verify acknowledged ledgers after recovery.
The complementary power-loss target separates volatile bytes from durable bytes:
ordinary `Flush()` leaves data volatile, the engine's durable flush promotes it,
and each modeled power cut discards the remaining volatile state before recovery.

Ordinary v8 compatibility has a separate process-level differential campaign.
LiteDB 5.0.21 creates plain/encrypted v8 files; current read-only opens preserve
them. Identical generated mutations run independently on the legacy file, an
automatically converted copy, and a new checksum file, then compare full logical
and secondary-index snapshots. The released engine must reject both converted
and new checksum files without changing their data/WAL bytes:

```bash
python3 scripts/test-v8-differential.py --seeds 3 --operations 80
```

## Execution tiers

The `Fuzz` workflow shards PR smoke targets across Linux x64/Arm64, Windows,
and macOS, runs both .NET 8 and .NET 10, and varies timezone/culture without duplicating the full seed range.
Windows also runs persistence/crash targets. A small x86/x64 .NET Framework 4.8.1
harness executes the `netstandard2.0` BSON/index/sort paths under NLS. Scheduled
nightly jobs use a `github.run_id`-derived seed and a 150-minute total budget (retained-corpus replay
included) under execution-coverage collection, inside a 170-minute step limit and the three-hour job limit; the v5
differential also runs nightly. Failures are grouped by stable ID, summarized, and
open or update one upstream issue while retaining raw artifacts. The retained corpus
(`interesting-corpus.jsonl` with the `interesting-inputs/` its cases replay, and the coverage
corpus) travels between nights through `actions/cache`: it is restored before the run under a
versioned key (`fuzz-corpus-v2-...`) and saved whenever the campaign finished its final corpus
merge without a budget stop (`corpus-complete.json`), also on a night that findings make red.
A restored case whose input is missing is dropped and reported in the run summary; a case re-pinned
after a declared generation-contract change is reported there too. A manual `campaign` dispatch
accepts hour/day durations and requires a self-hosted runner labeled
`self-hosted`, `linux`, `x64`, and `litedb-fuzz`; it is intentionally never
scheduled because GitHub-hosted jobs cannot complete 24–72 hour campaigns.

Suggested local tiers:

```bash
# PR-like smoke
dotnet run --project LiteDB.Fuzz -c Release -f net8.0 -- --target all --seed 2947 --count 30

# focused investigation
dotnet run --project LiteDB.Fuzz -c Release -f net8.0 -- --target wal,shared --seed 50000 --duration 2h --workers 2

# opt-in long campaign
dotnet run --project LiteDB.Fuzz -c Release -f net8.0 -- --target all --seed 100000 --duration 48h --workers 4
```

The permanent seed corpus is in `Corpus/regressions.json` and is executed once
for each selected target in every normal runner invocation, in addition to the
requested generated seed shards. A new real finding
should be minimized, added there with its target and reason, and accompanied by
a focused xUnit regression whenever practical.

## Publishing raw results

GitHub Actions always uploads the raw run directories. Maintainers can also
publish a completed local/hosted campaign to `litedb-org/LiteDB-Artifacts`:

```bash
scripts/publish-fuzz-artifacts.sh artifacts_temp/fuzz issue-2947-smoke
```

The publisher refuses dirty artifact clones, creates a date/label directory,
commits the unchanged raw files plus summaries, and pushes `main`.

## Targeted checksum campaigns

The `Checksums` CI jobs run pinned corpus cases and 28-case deterministic smoke
replays on Linux/.NET 8 and Windows/.NET 10 for PRs and `dev` pushes. Every day at
02:23 UTC they additionally run the four checksum targets plus compact-crash, mvcc-retirement and mvcc-checkpoint for a **three-minute
wall-clock budget per platform**, with two seed shards and 30-second fresh-process
epochs. Seeds rotate with the workflow run ID. A failed target fails its job after
uploading the raw probe images, random input, traces and replay descriptor. This
short daily campaign is separate from the existing 150-minute general nightly job.
Manual `smoke`/`nightly` dispatches exercise the short campaign too.

Run a longer local campaign (on Linux, `/dev/shm` keeps artifact writes in RAM):

```bash
dotnet run --project LiteDB.Fuzz -c Release -f net8.0 --no-build -- \
  --target checksum-page,checksum-wal,checksum-migration,checksum-crash \
  --seed 2954001 --duration 12m --workers 2 --epoch-duration 30s \
  --artifact-dir /dev/shm/litedb-checksum-fuzz
```

Each case uses a small in-memory database. Only the latest data/WAL probe is
persisted per epoch, and successful duration epochs remove those images and raw
input. Preserve failure directories before reboot when using `/dev/shm`.
The crash device distinguishes ordinary flush from durable sync and samples
physical write prefixes (including AES block/sector/header boundaries), durable
snapshots and fully visible process-crash snapshots. It then interrupts repair a
second time. These are modeled storage failures, not claims about actual hardware
power-loss behavior. The model does not simulate corruption of previously synced,
untouched sectors. CRCs detect accidental corruption; they do not authenticate
adversarially rewritten content. Legacy payloads remain unprotected until written.

## Reader ownership regression (#2991)

The `concurrent` target exposed numeric managed-thread ID reuse after an async
continuation opened a cursor on a short-lived thread. A later checkpoint thread
could inherit that ID while the cursor still held its reader lease. Gate and
transaction ownership now retain the actual `Thread`; numeric IDs remain diagnostic.

`transaction-gate` randomizes nested reader counts and foreign release order against
an independent lease model. `cursor-handoff` forces owner retirement and GC, churns
new threads, varies early disposal versus full drain, checks snapshot contents and
rollback isolation, and overlaps the final release with a real checkpoint. Both
record random decisions and verify input/trace determinism; runtime scheduling and
thread IDs are deliberately excluded from the trace.

```bash
dotnet run --project LiteDB.Fuzz -c Release -f net10.0 -- \
  --target transaction-gate,cursor-handoff,concurrent --seed 2991 \
  --duration 5m --workers 2 --artifact-dir artifacts_temp/fuzz-2991
```

The `mvcc-retirement` target varies plaintext/encryption, BSON/compact payloads,
retirement history depth and repeated slot reuse. It tears promotion/root/witness
writes and unconfirmed reuse, loses volatile bytes, and crashes header repair
again. Oracles compare complete documents, secondary indexes, untouched data and
pinned snapshots. Metadata mutation and separate-process lease tests remain in
`MvccRetirementCorruption_Tests` and the MVCC process suites.

The separate `mvcc-checkpoint` target starts with a published retirement chain and
reused slots, then interrupts a full checkpoint during backfill, root removal,
salt rotation or WAL truncation. It varies physical tear prefixes and failed syncs,
including two torn recovery attempts. Full payload/index and untouched-data
oracles also check read-only byte preservation and successful root/WAL removal on
retry. The latest data/WAL images are saved before recovery checks. Keeping this
target separate preserves the existing retirement corpus input and trace hashes.

`transaction-handle` checks retired-thread commit, rollback and facade abandonment against an independent full-state/index model on Direct and default/legacy Shared, including encrypted files and repeated cold reopen. Direct turns interleave two handles on peer facades with independent commit/rollback outcomes.
The `shared` workload uses the default protocol. Its two WAL-clear cuts admit
peers after the crash worker exits because mapped truncation requires exclusive
mapping ownership; all other cuts keep concurrent admission. `shared-legacy`
explicitly selects `SharedOneFile=false` and retains concurrent admission at every
cut. Both require the exact durable crash marker and compare cold recovered rows
with acknowledged ledgers. `shared-wake` exercises Linux futex return dispositions
(success, EINTR, EAGAIN, timeout and EIO), requiring the injection hook, preserved
unrelated control bytes and a successful subsequent wake.
