# Cursor disposed on another thread corrupts its transaction's open-cursor list

Pins dev commit `e80e43e6ed1d27ef307f7c3737b89df12db32a57`. Since #3135 the
Shared cleanup worker disposes an abandoned result's cursor on its own thread,
including a cursor of an explicit transaction. No published package contains
#3135.

The public-API proof uses a plain `LiteEngine`, which has the same transaction
and cursor code: inside an explicit transaction, the transaction's thread opens
20000 cursors while a second thread disposes them, for up to 20 rounds.

The known-bad engine keeps the transaction's open cursors in an unsynchronized
list: concurrent registration and removal leave null or stale entries, so a
cursor operation throws, `$open_cursors` lists the wrong cursors or `Commit()`
fails (exit 0, `REPRODUCED:`). The candidate keeps the list exact in every round
(exit 1, `FIXED:`). Other outcomes exit 2.

The Shared form (the owner enumerating `$open_cursors` while the cleanup worker
removes its abandoned cursor) is in the registered xUnit guards.

A stuck disposer or an empty query reports `UNEXPECTED:` (exit 2), never a
reproduction.

## Running both variants

The known-bad package `0.0.0-knownbad.e80e43e6ed1d` is built from the pinned
commit into a local feed first (see
[regression proofs](../../../docs/rules/safety-evidence.md#regression-proofs)):

```bash
python .github/scripts/regression_proof.py pack-known-bad \
  --commit e80e43e6ed1d27ef307f7c3737b89df12db32a57 --feed /tmp/litedb-known-bad-feed
export RestoreAdditionalProjectSources=/tmp/litedb-known-bad-feed
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3135_OffThreadCursorRemoval
```
