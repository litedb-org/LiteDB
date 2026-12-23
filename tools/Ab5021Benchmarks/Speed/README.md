# Speed report

Report-only timings of LiteDB 5.0.21 and one or two v6 revisions, by document size, by API and by number of
concurrent callers. There are no thresholds and it is not a required check. The Phase 1 gate in the parent
directory does not use any of this code, and its scenarios, limits and noise rules stay as they are.

Measure on GitHub Actions only; the program and `run.py` refuse to measure elsewhere. `SpeedV5 --smoke` and
`SpeedV6 --smoke` run every scenario once at a tiny size and print no measurements. They are safe to run locally.

```sh
gh workflow run speed-report.yml -R JKamsker/LiteDB --ref <branch> \
  -f candidate_repository=litedb-org/LiteDB -f baseline_ref=<before SHA> -f candidate_ref=<after SHA>
```

`sets` takes a JSON list to run less, for example `["commit"]`. Every set, operating system and framework is a job
of its own. All libraries of a comparison run in the same job.

## Sets

| Set | Content |
|---|---|
| `small`, `medium`, `heavy` | The three documents of the [allocation report](../Allocations/README.md), 10,000 of them, read and written through `BsonDocument`, runtime mapping and (v6) generated mapping |
| `lookup` | One index lookup split into building the expression and running the query, for each way of writing it |
| `commit` | Single writes and a bulk insert with and without automatic checkpoints, and the checkpoint on its own |
| | v6 also runs it as `one_sync`, with [checkpoint mode 1](../../../docs/checkpoint-modes.md), and as `one_sync_lazy`, which also stops Linux from writing the log out while it grows. The step from the default to `one_sync` shows what the additional syncs cost. `one_sync_lazy` shows whether writing the log out early costs time: in a separate comparison with equal syncs it made no difference to the total. The mode is not safe after a power failure and only serves the diagnosis |
| `fields` | A count and a projection of one field near the front of heavy documents, and of the same field stored last |
| `reads`, `inserts`, `inserts_durable` | 1, 16, 256 and 1,000 concurrent callers |
| `scaling` | Finds by 1, 2, 4 and 16 threads on one shared database, and with a database per thread. The difference is what sharing costs; the rest is the limit of the machine |
| `writers` | Inserts by 1, 4 and 16 threads with the default checkpoint size and with a ten times larger one |

The suffix `_memory` (`commit_memory`, `writers_memory`) puts the database files on a RAM disk, on Linux only. What
remains slower there is not the disk's doing.

## Settings

- v6 runs with `DurableCommits=false` ([D-12](../../../docs/v6-decisions.md)), because 5.0.21 has no durable commits.
  Only `inserts_durable` turns them on, and it leaves 5.0.21 out.
- All libraries use the same data, seeds, collation and default pragmas. `CHECKPOINT` differs only where the name of
  a scenario says so, and for the finds, where the log must stay as it is.
- Tiered compilation is off, as in the gate.
- Every result is checked. A failed check ends the process, and the job fails.

## Timed loops

One process measures one library, one API and one round. Each scenario runs a warmup and three timed loops, with a
garbage collection before each. The value of a round is the median loop divided by the number of operations. There are
ten rounds, and the order of the libraries rotates. The report states the number of operations per loop and the
shortest loop of any round. `Shared/Sizes.cs` sets the numbers.

Lookups that write a value into the expression text use a value only once. 5.0.21 keeps every text it has compiled, so
a repeated value would measure its cache.

The marks compare the ranges of the ten rounds:

- no mark: the ranges do not overlap;
- `*`: they overlap, but all rounds, compared pairwise, agree on the direction;
- `~`: within the noise.

The brackets are the most extreme quotients single rounds allow, not confidence intervals.

## Concurrent callers

One process measures one cell for five seconds: workload, number of callers, style and library. There are five rounds.
Each caller has one operation outstanding at a time.

- `threads`: every caller has a dedicated thread.
- `pool`: every operation is a work item in the queue of the thread pool, with the pool's default settings. This is
  what `Task.Run(async () => { while (…) { operation(); await Task.Yield(); } })` does, and how a web server runs
  requests. The latency includes the wait for a pool thread.

`find_checkpointed` reads right after a checkpoint, so no page lookup consults the log index. `find_with_log` updates
every document first and leaves the changes in the log. All pages are in the cache in both cases.

The inserts are small documents with one commit each. After the run, every acknowledged insert must be stored and
indexed exactly once, and no failed insert may be stored.

Both libraries allow 100 open transactions. More dedicated threads than that are refused in large numbers, and the rate
then mostly shows how much work the refusals leave over. The thread pool stays below the limit.

Failed operations, such as a lock timeout or a refused transaction, are counted by reason. The caller then waits a
millisecond and goes on. `throughput.csv` also has the processors used and the lock contentions. The rate counts the successes within the five seconds. A process that crashes or hangs, or
stores a wrong result, is listed at the top of the report, and the job fails after all cells have run.

Hosted runners have three or four processors. Do not extrapolate to larger machines. Every report states the number of
processors and the time to flush 8 KB to the disk, because that time decides the durable numbers.
