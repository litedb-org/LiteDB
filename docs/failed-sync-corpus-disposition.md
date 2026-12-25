# Failed-sync corpus compatibility decision

[PR 3232](https://github.com/litedb-org/LiteDB/pull/3232) changes which device calls an open makes.
The permanent cases `checksum-crash:4058733:111`, `checksum-crash:3163459:201` and
`compact-crash:2937:64` are pinned again for that. Their seeds, counts, assertions and former hashes
stay. Neither the file format nor a guarantee of a commit or a recovery changes. Decided by the
implementing agent.

## What changed

- `AesStream` syncs only what its constructor wrote. Before, every open of an encrypted file synced it.
  A reader could then take the only report of a failed sync, and nobody wrote the lost bytes again.
- The recovery of a header journal syncs the journal and writes a header again that is already
  published. Before, it only synced the data file. The header could be a page that only the cache still
  had, left by a process that was killed right after a failed sync.

Both targets sample a crash image at every modeled device event and consume random words for each
sample. As [the WAL padding decision](wal-padding-corpus-disposition.md) explains, another number of
events changes the consumed input, the later scenarios and the trace.

## Evidence

- All three cases complete every oracle and differ only in the two hashes. .NET 8 and .NET 10 give the
  same new hashes.
- With both changes undone and everything else kept, all three cases give their former hashes. With only
  the first one undone, `compact-crash` does and the two `checksum-crash` cases do not.
- 16 persistence targets at seed 2947, count 40, and their permanent cases ran on `f0060321a` (before)
  and `941f3f016` (after). Input and trace are the same for all of them except `checksum-crash` and
  `compact-crash`.

No [generation contract](fuzz-generation-contracts.md) is declared. The retained nightly cases that the
registry covers are of `wal`, `power-loss` and `shared`, whose traces are the same before and after.
