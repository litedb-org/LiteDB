# Fuzz generation contracts and retained-corpus re-pins

A retained interesting case (`interesting-corpus.jsonl`, carried between nightly runs in
`actions/cache`) pins the SHA-256 of its recorded input and of the trace its recording build
produced. Some targets trace values that the engine determines, not the fuzz input. `wal` traces the
number of I/O events its fault schedule saw and which event fired. `power-loss` traces its phase-hit
counts. `shared` traces its child processes' exit output. A change to the engine's I/O sequence
therefore changes these traces for the same recorded input. Every retained case recorded before the
change then fails with `CORPUS_TRACE_CONTRACT_DRIFT`, although its replay passed every oracle. As
[the WAL padding decision](wal-padding-corpus-disposition.md) explains, such drift is a change to the
generation contract, not a storage defect. It still needs an explicit disposition.

## The registry

[`LiteDB.Fuzz/Corpus/generation-contracts.json`](../LiteDB.Fuzz/Corpus/generation-contracts.json)
declares each such change. An entry has:
- a version, higher than every earlier one;
- an id;
- the targets whose traces it changes;
- the reason, naming the change that caused it;
- this decision.

New retained cases record the current contract (the highest version) in `GenerationContract`. Cases
from before the registry existed have 0.

When a campaign replays a retained interesting case, it checks whether the case is stale: recorded
under an older contract than a change that lists its target. A stale case:

- replays **without its trace pin**. Its input pin and every oracle still apply. A missing or
  exhausted input, an input-hash mismatch, or any oracle failure fails exactly as before.
- is re-pinned only if that replay passed, to the trace it produced. It records the newest contract,
  and its old hash moves to `PreviousTraceHashes`. Each re-pin is appended to
  `interesting-corpus-repinned.jsonl`, with the case, both hashes, the change id, its reason and its
  decision. The run summary reports it like a dropped case.
- is exact again from then on: the next campaign replays it under the new pin.

A retained case of a target that no change lists, or one already recorded under the current contract,
still fails on any trace drift. Coverage-corpus cases carry no pins. Permanent `regressions.json`
pins are never re-pinned automatically: they follow the manual process of the WAL padding decision,
with `previousHashes` and a `corpus-repinned` ledger disposition per case. No case is dropped.

Add an entry only when a change has been shown to alter the trace of passing replays for the same
input. Show it by replaying the retained corpus on the parent and on the changed revision, and say
which change caused it. Never add one to hide a replay that fails an oracle.

## v6 phase 1 (contract 1)

Contract 1 is in [`generation-contracts.json`](../LiteDB.Fuzz/Corpus/generation-contracts.json) on
v6 phase 1. The evidence and the per-case old and new pins are below.

EVIDENCE_PLACEHOLDER

## Limits

- A re-pin trusts the first passing replay under the new contract. It proves that the case still
  passes every oracle and still consumes its recorded input. It does not prove that the new trace is
  the "right" one: the trace is engine-determined, and no independent reference exists.
- The next replay under the new pin checks that the re-pinned trace is reproducible.
- The re-pin is saved only when the night saves its corpus (`corpus-complete.json`). Until then each
  night re-pins the same cases again, with the same result.
