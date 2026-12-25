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

Change: `v6-p1-wal-write-path` (version 1), on v6 phase 1. Phase 1 rewrites the WAL write path:
coalesced final-frame padding without the equal-length `SetLength` (525b34397, the change of
[the WAL padding decision](wal-padding-corpus-disposition.md)), fewer length queries (a09f65e97),
plain Linux extent reservation (439e4c882), grouped Direct commits behind durability tickets
(b1213234a) and the process-owned Direct host (496798767). For the same recorded input, this changes
what the three targets trace:
- the I/O events that `wal`'s fault schedule counts and fires on;
- the phase hits that `power-loss` records;
- the output of `shared`'s child processes.

Evidence. The retained corpus is the one dev nightly
[48919918965](https://github.com/litedb-org/LiteDB/actions/runs/48919918965) saved
(`fuzz-corpus-v2-persistence-net10.0-48919918965-1`, recorded at dev b39b0009b):
- **Dev at the phase-1 base 18891d78f** replayed it with no trace drift
  ([nightly 49447963987](https://github.com/litedb-org/LiteDB/actions/runs/49447963987)).
- **v6/phase5 d232ed6d8** replayed it
  ([nightly-equivalent 49508753181](https://github.com/litedb-org/LiteDB/actions/runs/49508753181)).
  All 8 retained interesting cases of each of `wal`, `power-loss` and `shared` (24 cases) completed
  every oracle and failed only `CORPUS_TRACE_CONTRACT_DRIFT`. No other target drifted.
- **Per phase** ([run 49718142507](https://github.com/litedb-org/LiteDB/actions/runs/49718142507)).
  Each phase replayed every retained `wal`, `power-loss`, `shared` and `vector` case directly, and ran
  a nightly-equivalent corpus replay of every persistence target:

  | Revision | wal | power-loss | shared | vector | other targets |
  | --- | --- | --- | --- | --- | --- |
  | dev 18891d78f (phase-1 base) | 8 pass | 8 pass | 8 pass | 8 input exhausted (#3172) | pass |
  | phase 1, phase 2 | 8 drift | 8 drift | 6 drift, 2 pass | 8 input exhausted | pass |
  | phase 3, 4, 5 | 8 drift | 8 drift | 8 drift | 8 input exhausted | pass |

  An independent review diffed all 24 drifting traces line by line (dev 18891d78f against phases
  1–5). The differences are trace-only:
  - **`wal`:** the only cause is 525b34397, which removed the equal-length `SetLength`. In all 8 cases,
    removing the `log.SetLength` events from both fired-event sequences makes every scenario
    identical, including the document sets and the LiteException counts. The shorter event sequence
    shifts later `FailAt` indexes, and a few schedules beyond its end no longer fire.
  - **`power-loss`:** the only difference is extra `power-transaction` lines (6–27 per case, at
    `wal-page-before-write`/`wal-page-after-write`). No line is removed. Every `power-cut-result` line
    (recovered outcome, acknowledged, phase hits, transactions) is byte-identical.
  - **`shared`:** once the stack frames in the child's `FailFast` output are stripped and the phase-3
    `held-lease-checkpoint` lines are removed, every trace equals dev's on phases 1–5.

  Every drifting case completed all of its oracles. The first differing trace line names the cause:
  - `wal` 922047339: at step 26, dev fires on `log.SetLength(73728)` and phase 1 on a different event.
  - `power-loss` 922047339: phase 1 adds commits at `wal-page-after-write` and `wal-page-before-write`.
  - `shared` 922418968: at step 13, the stack in the child's `FailFast` output differs.
  - `shared` 922047339 and 923047342 match on phase 2 but drift on phase 3, which adds
    `held-lease-checkpoint` trace lines (contract 2 below).

Pins before, and the trace v6/phase5 produced. Hashes are SHA-256, shortened here; the full values are
written to `interesting-corpus-repinned.jsonl` when a re-pin happens.

| Target / seed / count | Signature | Trace pin before (dev) | Trace on v6/phase5 |
| --- | --- | --- | --- |
| power-loss / 922047339 / 508 | `52B48A39CF374A0D` | `4A8C7EA086241230…` | `27EAFCBF6C25CD31…` |
| power-loss / 922418968 / 1307 | `A2551A6C27FCCD9A` | `0390F558DE796961…` | `B2D0128523CCBC04…` |
| power-loss / 922523697 / 1151 | `241B6622272F5F7B` | `1EF99448267D50BB…` | `51CA815118B55710…` |
| power-loss / 922628426 / 939 | `6FC9D085FA4D88C2` | `C39AA3412AEF5553…` | `518252EFDAF53154…` |
| power-loss / 922733155 / 1053 | `9705390315A7B847` | `B70B003B9A87A839…` | `1B4AB1F522B18C6F…` |
| power-loss / 922837884 / 1052 | `8CC887063C2797B4` | `0C1132428FAA06CA…` | `76976ADB88080670…` |
| power-loss / 922942613 / 940 | `65402FE6670C46AE` | `4833B896D1520831…` | `BD21D5F58D7F8345…` |
| power-loss / 923047342 / 575 | `FDE8CEF164C65320` | `09463913D67E5F26…` | `237B6FDBF3EAA3F0…` |
| shared / 922047339 / 7 | `7022A645999E76C7` | `1789784D0C0A2F72…` | `CFAEDEABFBD4DD5A…` |
| shared / 922418968 / 58 | `CDA263F34B6E952A` | `93E8FBD0B4271538…` | `ADD49C34903F1F61…` |
| shared / 922523697 / 60 | `1921C5103AF0F0D5` | `BEAE36CC03A8E45C…` | `EEF39D6FFE812169…` |
| shared / 922628426 / 60 | `8E070B6CDC93AD0F` | `960FEB3F0A16E8EE…` | `0F3E0D07612854DF…` |
| shared / 922733155 / 56 | `16807A42ABD47A16` | `F6032C9CB1B1F4A2…` | `7D2D26E02D94BAC1…` |
| shared / 922837884 / 57 | `7D2E1CB105D09613` | `01AE232B7983D7E0…` | `E13CC0736FC9823E…` |
| shared / 922942613 / 57 | `31F4966638EDCEBA` | `67A83BD248699A0B…` | `4273A155B6E01067…` |
| shared / 923047342 / 7 | `3A1E146C2B2DEB26` | `9F9988C5D1BFE13D…` | `B8ADF775CC9C3005…` |
| wal / 922047339 / 1366 | `47231963DB163105` | `E855E3E71BA4514B…` | `8A923E6DC22891A5…` |
| wal / 922418968 / 2945 | `B4BC378FC2E3E759` | `A62CB0232B606DD2…` | `923EBB4DCCA91C64…` |
| wal / 922523697 / 1375 | `AD8632FD9D3B3629` | `EEC2D1CB83D388F9…` | `A006A93751B12EED…` |
| wal / 922628426 / 1447 | `AD8632FD9D3B3629` | `D88F5B6DD73F0590…` | `F9BA5AE252E62973…` |
| wal / 922733155 / 1485 | `B4BC378FC2E3E759` | `3E285AE1840D10D9…` | `56EB9DAEC3006A9D…` |
| wal / 922837884 / 1475 | `B4BC378FC2E3E759` | `530101AB8E8402C5…` | `167402D4C9F0BE50…` |
| wal / 922942613 / 1368 | `47231963DB163105` | `CDD984C74F944363…` | `8A3F4E5C18AB4057…` |
| wal / 923047342 / 1361 | `AD8632FD9D3B3629` | `3F782652E194A3A7…` | `299F97C8F3F4E6E8…` |

The vector cases of the same corpus fail on dev itself with "Recorded fuzz input was exhausted"
([#3172](https://github.com/litedb-org/LiteDB/issues/3172)). That is an input-contract change on dev
that cannot be re-pinned, so this decision does not cover it.

## v6 phase 3 (contract 2)

Change: `v6-p3-shared-held-lease` (version 2), on v6 phase 3, `shared` only. After each round, phase 3
runs the held-lease checkpoint scenario (`SharedHeldLeaseCheckpoint`, traced as
`held-lease-checkpoint`), and its Shared engine changes alter the stack in the children's `FailFast`
output. Two retained `shared` cases, 922047339 and 923047342, still reproduced on phases 1 and 2. They
drift on phase 3 only by the added `held-lease-checkpoint` lines and the child stack, and they pass
every oracle ([run 49718142507](https://github.com/litedb-org/LiteDB/actions/runs/49718142507)). A
`shared` case recorded under contract 1 (on phases 1 or 2) is therefore re-pinned once more on phase 3.

## Strong name (contract 3)

Change: `v6-strong-name` (version 3), `shared` and `shared-legacy`. LiteDB and `LiteDB.Fuzz` are
strong-named again ([D-36](v6-decisions.md)). The stack in a killed child's `FailFast` output names
generic type arguments with their full assembly name, so its `PublicKeyToken=null` became
`PublicKeyToken=4ee40123013c9f27`. No engine behaviour is involved: for seed 2947, count 30, the traces
before and after are byte-identical once that token is removed, and every oracle passes. No other
target traces the output of a child process. Decided by the implementing agent.

## Limits

- A re-pin trusts the first passing replay under the new contract. It proves that the case still
  passes every oracle and still consumes its recorded input. It does not prove that the new trace is
  the "right" one: the trace is engine-determined, and no independent reference exists.
- The next replay under the new pin checks that the re-pinned trace is reproducible.
- For `wal` and `shared`, the retained cases record no input: their input hash is the SHA-256 of an
  empty input (`E3B0C442…`). The input pin is therefore vacuous for them, and only their oracles guard
  the unpinned replay.
- A re-pin does not check that the case still reaches the semantic `Signature` it was retained for.
  For example, the number of novel `wal` states fell from 64 to 62–63. This is a coverage question,
  not a safety one.
- The `shared` trace includes the children's full .NET stack text. That text drifts with runtime patch
  versions and with engine signature changes, and no registry entry covers either. Stripping the
  frames would itself be a contract change and is left to a follow-up.
- The re-pin is saved only when the night saves its corpus (`corpus-complete.json`). Until then each
  night re-pins the same cases again, with the same result.
