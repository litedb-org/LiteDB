# Abandoned Shared result from the cached snapshot keeps its reader lease

Pins dev commit `e80e43e6ed1d27ef307f7c3737b89df12db32a57` (the state after #3135 and #3137).
No published package contains the #3135 cleanup this gap belongs to.

The public-API proof opens a Shared connection, reads the same row four times so
the connection installs its cached snapshot, then enumerates one row of a
160-row scan (large enough to stream) and drops the enumerator without
disposing it. It collects garbage and retries `Rebuild()` for up to 10 seconds.
A control `Rebuild()` before the scenario must succeed.

Both connections pin the lease-file Shared protocol (`shared one file=false`), where the
cached snapshot lives, as `SharedCachedAbandonedReader_Tests` does. Under a one-file default
the stream would never come from that snapshot and the repro would report `INCONCLUSIVE:`.
The known-bad package has no one-file protocol and ignores the unknown key, so there is no
meaningful one-file variant of this repro.

The scan runs while a second connection holds the database mutex in an open
write transaction. Every uncached read path waits for that mutex, so a scan that
completes within 5 seconds came from the cached snapshot. Otherwise the repro
reports `INCONCLUSIVE:` and exits 2 rather than testing another path. Cached
reads need a volume that supports the Shared coordination page (for example
ext4, XFS, Btrfs, NTFS, APFS; not overlayfs or tmpfs) and
`LITEDB_DISABLE_SHARED_MAPPED_READS` unset. On Windows, coordination also needs a
database path of at most 239 characters. The runner's own directory nests too
deeply for that (about 270 characters on a CI checkout), so the repro uses it only
while the path stays short and otherwise uses a short directory under the
temporary root. A path that is still too long reports `INCONCLUSIVE:` before the
scenario runs.

The known-bad engine never releases the abandoned result's reader lease, so
every `Rebuild()` is refused with "Close shared readers before rebuilding the
database." (exit 0, `REPRODUCED:`). The same lease stops every process sharing
the file from checkpointing past it. The candidate releases it once the result
is collected and the rebuild succeeds (exit 1, `FIXED:`). Other outcomes exit 2.

The in-process cases (warm, writer-pressure wrapper, retired snapshot; queued,
rejected and throwing cleanup dispatch) are in the registered xUnit guard.

## Running both variants

The known-bad package `0.0.0-knownbad.e80e43e6ed1d` is built from the pinned
commit into a local feed first (see
[regression proofs](../../../docs/rules/safety-evidence.md#regression-proofs)):

```bash
python .github/scripts/regression_proof.py pack-known-bad \
  --commit e80e43e6ed1d27ef307f7c3737b89df12db32a57 --feed /tmp/litedb-known-bad-feed
export RestoreAdditionalProjectSources=/tmp/litedb-known-bad-feed
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3135_WarmAbandonedReader
```
