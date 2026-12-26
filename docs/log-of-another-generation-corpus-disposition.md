# Corpus compatibility decision for logs of another generation

[PR 3252](https://github.com/litedb-org/LiteDB/pull/3252) changes which device calls a recovery makes.
The permanent cases `checksum-crash:4058733:111` and `checksum-crash:3163459:201` are pinned again for
that. Their seeds, counts, assertions and former hashes stay. Neither the file format nor a guarantee of
a commit or a recovery changes. Decided by the implementing agent.

## What changed

- An open that ends a finished checkpoint cuts the frames of the obsolete log together with the footer
  that proves that they were copied. Before, it cut only the footer, and a second step cut the frames.
- After the conversion of a 5.x file, and after a tail of the log was cut, the pooled readers of the log
  are closed. Their buffers could still hold what the log had before it was cut.
- The reader that recovers a header journal is closed for the same reason once the log is cut.

A closed encrypted reader flushes its stream, which the model counts as a device event. The target
samples a crash image at every event and consumes random words for each sample. As
[the WAL padding decision](wal-padding-corpus-disposition.md) explains, another number of events
changes the consumed input, the later scenarios and the trace.

## Evidence

- Both cases complete every oracle and differ only in the two hashes. .NET 8 and .NET 10 give the same
  new hashes.
- With the three changes undone and everything else kept, both cases give their former hashes. With any
  one of them kept, they do not.
- `compact-crash:2937:64` keeps the hashes that
  [the failed-sync decision](failed-sync-corpus-disposition.md) pinned.
