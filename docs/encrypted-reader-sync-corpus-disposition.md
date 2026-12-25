# Corpus decision: readers of encrypted files no longer sync

Opening an encrypted stream used to sync it, also when it was opened for reading only. Commit
[ce246637](https://github.com/litedb-org/LiteDB/commit/ce246637) (#2821) removed the sync of a reader:
it wrote nothing, and the operating system reports lost writes to one sync only. A reader that got the
report could not write the bytes again, and the next sync of the log's writer would have succeeded without
them. The sync of a stream opened for writing stays.

This changes the crash sampling of two pinned cases, so both are pinned again with unchanged seeds, counts
and assertions. It changes a fuzz-generation contract, not a file format or a recovery guarantee.

## Why the input changes

[ChecksumCrashDevice](../LiteDB.Fuzz/Targets/ChecksumCrashDevice.cs) samples `before-sync` and
`after-sync` at every sync and consumes a random word for each. Scenarios and repeated recoveries share that
random stream, so fewer syncs change every later scenario. [The WAL padding
decision](wal-padding-corpus-disposition.md) explains the hashes and this effect in detail.

| Case | Input SHA-256 | Trace SHA-256 |
| --- | --- | --- |
| checksum-crash / 4058733 / 111 | `B9184A7091AEE3C407DAA044417CAD759C74310D599C3E8FD93FD5A9BB1A6CB9` | `F9869F7753C261EE66D7B566B00BFFB14889AB155FA441053106B8B28E5047B5` |
| checksum-crash / 3163459 / 201 | `DBC2B8A13B6AC809F0DEE38A3E36D5440B0B0A57E7C9E55BDB2A88080E71D6BA` | `627AF51E5125C2C5ADF263668BDB4293999AE51606B55B23A3BC690922D25BFC` |

The first scenario of 4058733 is encrypted and has 111 events instead of 115.

## Evidence

- Both cases completed every assertion of the target and failed only the comparison of the input hash.
- The reader's sync is the only cause: with that one condition removed from `AesStream`, and everything else
  of this change kept, both cases match their previous input and trace hashes again.
- The input hashes are the same on Linux (.NET 8 and .NET 10) and Windows (.NET 10, job
  [Checksums](https://github.com/litedb-org/LiteDB/pull/3243#issuecomment-8074868972)).
- `Issue2821FailedSync_Tests.Readers_sync_nothing` guards the new behaviour. No other pinned case changed.

The previous hashes stay in `previousHashes`. Cases retained by nightly runs were not replayed here; a
trace that drifts there needs an entry as described in
[fuzz generation contracts](fuzz-generation-contracts.md).
