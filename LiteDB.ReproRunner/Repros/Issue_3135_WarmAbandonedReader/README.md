# Abandoned Shared result from the cached snapshot keeps its reader lease

Pins dev commit `e80e43e6ed1d27ef307f7c3737b89df12db32a57` (the state after #3135 and #3137).
No published package contains the #3135 cleanup this gap belongs to.

The public-API proof opens a Shared connection, reads the same row four times so
the connection installs its cached snapshot, then enumerates one row of a
160-row scan (large enough to stream) and drops the enumerator without
disposing it. It collects garbage and retries `Rebuild()` for up to 10 seconds.
A control `Rebuild()` before the scenario must succeed.

The known-bad engine never releases the abandoned result's reader lease, so
every `Rebuild()` is refused with "Close shared readers before rebuilding the
database." (exit 0, `REPRODUCED:`). The same lease stops every process sharing
the file from checkpointing past it. The candidate releases it once the result
is collected and the rebuild succeeds (exit 1, `FIXED:`). Other outcomes exit 2.

The in-process cases (warm, writer-pressure wrapper, retired snapshot; queued,
rejected and throwing cleanup dispatch) are in the registered xUnit guard.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run Issue_3135_WarmAbandonedReader
```
