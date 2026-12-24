# A `$transactions` query beside a running transaction stops the engine

Reproduces [LiteDB issue #3202](https://github.com/litedb-org/LiteDB/issues/3202) against the
published package `6.0.0-prerelease.355`. 5.0.21 has the same bug.

One thread runs ordinary transactions over 40 collections. The main thread queries
`$transactions` for up to 15 seconds. Between the end of a transaction and its removal from the
engine's list, its snapshots are disposed. The query asked them for their changed pages, and the
check that refuses a disposed snapshot counts as proof of a damaged file.

| Outcome | Exit | Meaning |
| --- | --- | --- |
| `REPRODUCED:` | 0 | The engine stopped, and header byte 191 requests a rebuild on the next open with `Auto-Rebuild=true`. |
| `FIXED:` | 10 | Every query was answered for 15 seconds, at least 100 of them saw a transaction of the other thread, that thread did not fail, the engine takes writes, and the byte is 0. |
| other | 2 | For example single failed queries, a failed writer on a running engine, or too few queries that saw a transaction of the other thread. |

The deterministic cases (a transaction held in the state between its end and its removal, and
a snapshot opened while `$snapshots` is being read) need internal access and are in the
registered xUnit guard.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3202_SystemCollectionStopsEngine
```
