# Data-page and WAL checksums (#2935)

Format **10** introduced complete data-page checksum coverage. New databases
use **11** for BSON-only creation or **12** for Auto compact creation,
retaining the index-ordering contract and checksum encoding. The checksum-only conversion described below is followed by index
migration: that additional work can rewrite indexes and use significant WAL/temp
space. Legacy read-only opens that require index migration fail without changing
the files. See [index migration](collation-runtime-compatibility.md).
Writable opens of formats 8 and 9 automatically recover/checkpoint their legacy
WAL, sync both files, and durably publish v10 with **mixed** data-page coverage.
Cutover overwrites only the header and uses **32 KiB** of temporary WAL (plus the
8 KiB encryption preamble when encrypted), independent of allocated data size.
Untouched data pages stay legacy; ordinary writes/checkpoints checksum them lazily.
Draining an existing legacy WAL still requires its normal checkpoint work.
Documents and indexes are not rebuilt and no permanent backup is created.
Keep a backup if the file must remain usable by an older engine. Read-only legacy
opens do not convert or modify either file. The `Upgrade=true` v7 rebuild path
remains available and produces fully checksummed v10.

<a id="threat-model"></a>
**Threat model.** Checksums detect damaged bytes: torn and partial writes, lost
or reordered unsynced writes, and media or transfer corruption of a page or a
WAL frame. Recovery from crashes and power loss stays in scope. Substituting or
splicing files is **out of scope** for v6 (decision D-07,
[v6 decisions](v6-decisions.md)): a page, WAL frame or header journal carries no
identity of the database it belongs to, so a WAL or journal paired with another
database's data file, pages copied between databases, or an old data file
restored next to a newer WAL can pass every checksum and recover into a state
that was never committed. What v6 does detect is a WAL of another generation: it is
not replayed, and the open is refused while it holds commits that the data file does
not have ([below](#logs-of-another-generation)). Three cases are not detected: a WAL of the
same generation, as when two copies of one file both went on (with two- or one-sync
checkpoints also a WAL of the generation before); a data file whose header is damaged,
which the footer at the end of the WAL repairs before the WAL is replayed (an intact header of
another file is never replaced, also not that of a 5.x file, which has no checksum); and a plain 5.x log
beside a 5.x file, which is replayed as 5.0.21 does, unless it commits the header of
another database or a page out of range. Such a mix comes from changing the files outside
LiteDB (an operator or an attacker). Binding the data file, WAL and header journal to one
database identity needs a format change and is planned for v7
([3154](https://github.com/litedb-org/LiteDB/issues/3154)).

Older engines reject the v10 data header before reading the new WAL layout.
Legacy WALs retain the legacy recovery rules until conversion: checksums cannot
retroactively verify writes made by older engines. Unknown future formats are
rejected. Do not edit the version byte to bypass the format boundary.

## Data pages

Pages remain 8192 bytes, with unchanged payload and index layouts. Byte 31 is the
page-format marker:

| Marker | Meaning |
| --- | --- |
| `00` | Legacy; allowed only for non-header pages at or below `LegacyLastPageID` while coverage is `Mixed` |
| `A5` | Checksummed v1; CRC validation is mandatory |
| `FF` | Reserved extended page format; rejected by this engine |
| All other values | Unknown; rejected |

Legacy and checksummed markers differ in four bits. A single-bit change cannot
downgrade a checksummed page to legacy, and every single-bit change of either
marker fails closed. This is not protection against deliberate edits or arbitrary
multi-bit corruption that recreates a valid legacy marker. Future engines must
durably promote the global file version before writing an extended page format;
reserving `FF` does not authorize v10 writers to use it.

For checksummed data pages, bytes 14–17 (the old persisted transaction ID) hold a
little-endian CRC32C (Castagnoli). The CRC covers the entire plaintext page,
including the marker, with those four checksum bytes treated as zero. Reads
validate the CRC and page ID before parsing. Legacy pages retain their historical
transaction field and still undergo page-ID validation. Every v10 WAL payload
uses `A5`, but retains its live transaction ID and relies on the frame CRC.
Checkpoint stamps the data CRC when writing that payload to the data file.

The database header is always checksummed. It reserves bytes 109–124 for a random
128-bit WAL-generation salt and bytes 125–128 for the `CRC1` marker, checked
independently of the version byte. Byte 160 holds coverage (`A5` = Mixed,
`5A` = Complete); bytes 161–164 hold little-endian `LegacyLastPageID`, zero for
Complete. These permissions come only from a checksum-validated header. New
pages beyond the legacy boundary always require checksums, including pages
allocated from previously unused preallocation. Reused legacy page IDs are stamped
with checksums on write. Rollback does not migrate data pages.

`$database.checksums` identifies the v10 checksum/WAL format; it does **not** imply
all old data pages are protected. `$database.checksumCoverage` reports `Legacy`,
`Mixed`, or `Complete`, and `$database.legacyLastPageID` reports the old-page bound.
Coverage remains conservatively Mixed even if normal writes have eventually
converted every old page. There is no background scan or migration cursor in
this change. An explicit `Rebuild()` produces Complete coverage, after which any
legacy marker is corruption. Until then, untouched legacy payload damage has the
same detection limits as the legacy format.

Data checksum failures raise `LiteException.CHECKSUM_MISMATCH` (140), including the
file origin and byte position, and stop an active engine. They are not silently
repaired or marked for automatic rebuild. Explicit rebuild validates pages and
records unreadable pages as salvage errors. Checksums detect damage; they do not
restore data when no intact copy exists. Damage that shows in an untouched legacy page,
such as a wrong page ID, is reported as `LiteException.INVALID_DATAFILE_STATE` (999)
instead and does mark the file, see [rebuild-recovery.md](rebuild-recovery.md).

## WAL frames

Every logical WAL page is stored as 8192 plaintext page bytes followed by a 64-byte
trailer (8256 physical bytes, less than 0.8% space overhead). Engine page addresses
remain logical multiples of 8192. Trailer offsets and integer encodings are:

| Offset | Size | Meaning |
| --- | --- | --- |
| 0 | 4 | `WAL1` magic |
| 4 | 4 | CRC32C of page and trailer, with this field zeroed |
| 8 | 16 | Generation salt copied from the durable data header |
| 24 | 8 | Logical WAL position, little-endian |
| 32 | 4 | Transaction's distinct physical-slot count |
| 36 | 8 | Transaction digest |
| 44 | 8 | Commit sequence, or zero for an unconfirmed frame |
| 52 | 12 | Reserved zeros, included in the frame CRC |

The page retains its transaction ID and confirmation flag. Each slot contributes
a position-dependent nonlinear 64-bit mix of its page CRC and generation salt to
the transaction digest. Digests XOR these contributions, allowing a safepoint to
replace a slot's contribution without rereading its page. The nonlinear mix avoids
the cancellation of identical bit changes that occurs with a simple XOR of CRCs.
The confirm frame includes itself in its final count and digest. Commit sequences
are consecutive within a generation, detecting a lost confirmation even if its
slot instead contains an intact unconfirmed frame.

Safepoints can reuse only unconfirmed slots **after** the latest confirmation.
Earlier slots are frozen: rewriting them could tear an already-synced WAL prefix
and make recovery discard an acknowledged intervening transaction. Rollback
releases its checksum bookkeeping. Confirmations always append.

Checksums are computed before encryption. The trailer and page are encrypted
together using complete AES blocks; encryption and caller-stream wrappers forward
durable flushes to the underlying file. CRC32C uses hardware instructions on
supported .NET runtimes and a tested slicing-by-eight fallback elsewhere. These
are accidental-corruption checks, not cryptographic authentication.

## Recovery and checkpoint ordering

### Logs of another generation

Before anything is written, an open whose log does not start with a frame of the
data file's own generation compares the two files ([#2785](https://github.com/litedb-org/LiteDB/issues/2785),
decision D-44 in the [v6 decisions](v6-decisions.md)). There is no identity to compare (see the
threat model), so it compares content:

- Every page the log committed is in the data file: a crash came between the end
  of a checkpoint and the truncation of the log. The log is obsolete and is cut.
- A committed page is missing or different: the log belongs to another database, or
  to an older or newer copy of this one, and can be the only copy of its commits. The
  open is refused with `INVALID_DATABASE`, also read-only. Neither file changes, no
  copy is made, and the next open refuses again. If the page is damaged in the data
  file, the message names that page instead, because the log can hold the good version.
- The log commits nothing: it is cut like any unconfirmed tail.
- It is a 5.x log with commits beside a converted data file, or an encrypted log beside a
  data file opened without a password: refused, since nothing in it can be compared. Damage in the unused part of its
  first page does not hide an encrypted log.
- A log is put beside a database that a Direct engine has open without one, or a database is created in the
  log that a checkpoint left empty: the next write is refused and stops that engine, instead of overwriting the file, and
  so is a `Rebuild`, which would move the file away. The next open compares it as above. A log that is replaced
  while the engine still uses its own is not noticed: never change the files of an open database. On Unix, an engine
  whose files were moved away leaves the log at the old path alone when it closes, also an empty one: another process can have it open.
- A 4.x file is upgraded beside a log with commits or an encrypted log: refused. 4.x has no log, so it is another database's.
- A rebuild empties a log stream of the caller once the rebuilt file is in place, because the stream can still hold
  the old commits (`CHECKPOINT = 0`). If that fails or the process ends before it, the next open is refused; the data file alone
  has every commit then.
- It is not a log but a database with that name, such as `app-log.db` beside `app.db`: refused.
  The two names cannot be used together: rename one of the databases.
- It ends in the footer of a checkpoint, and the data file has the intact header of another
  database or of an older 5.x copy: refused, also when the footer itself is valid.
- A log that is not encrypted is refused with `NOT_ENCRYPTED` when the database is opened with a
  password, and a log with another password with `INVALID_PASSWORD`. A damaged first page of an
  encrypted log gives one of the two, unless the damage is in its unused part. Both messages name the log.
- It holds the header of a 5.x file, as an interrupted conversion or checkpoint of this
  engine leaves it, and the header in the data file is neither that one nor one that the log
  commits, also not a converted or torn form of them: the header is of another file or copy, and the open is refused. The header in the
  log never replaces the first page of an encrypted or v4 file. (A log of an interrupted
  conversion in which 5.0.21 then committed is an ordinary 5.x log beside a 5.x file.) A write that
  tore inside an AES block leaves 16 bytes of garbage there; in about one of 200 such cases they
  look like another copy, and the open is refused although the log is its own. The same happens
  when a power loss keeps no trailer of an unconfirmed log, but a document in it that holds
  the header of a 5.x page at the start of a page.
- An encrypted log with nothing but zeros is empty.
- An encrypted log that ends with its first page holds no transaction, so it is the one log that a
  refusal does not keep: if that page is damaged or has another password, the first write is refused,
  the close removes the log as it does with every empty one, and the next open works.

A log that starts with frames of the own generation is recovered by the rules below;
stale frames after them were checkpointed before. One such log is refused: its slots
were reclaimed by checkpoints beside a reader, and the data file is an older copy without the
record of it, so the commits after the first reclaimed slot would be cut. Recovery looks for that
only when it is about to cut the log, so an ordinary open reads its log once. Comparing a leftover log costs more:
about 300 ms for 200 MB, once. A data file that names
such a record cannot be opened without its own log, so beside a log of another generation the
open is refused as well, with the advice to put that log back. An older log of the own generation is not recognized: put back beside a newer data file it is
replayed over that file, or stops with a checksum error in the log (140), which a missing or older
log can thus cause as well as damage. If the data file is missing, empty, or
encrypted and cut off within its first page, and the log has commits, a writable open is
refused too, instead of creating a new database over that log. An interrupted creation
still opens: the header of a new file is synced before the first frame is written to its log. The candidate file of a rebuild is exempt: it
is only a copy.

**Damage.** A damaged log is refused when an intact committed page in it differs, with
one exception. After a checkpoint, a power loss can undo the truncation of the log and
still keep some sectors of the next, unacknowledged commit, which then tear an obsolete
log. Such a log contains the footer of its checkpoint (also a half damaged one, or one in
the middle of a longer file), or frames or a footer of the data file's own generation, or it is the
chain that a two- or one-sync checkpoint copied (the header names its last sequence), torn since. Each torn or
overwritten frame can hide the newest version of one page. In such a copied chain a blank frame counts as
torn, too, if no slots were reclaimed and the log has no footer: a failed sync can keep the length of a log without its bytes, while a
later open still copies them from the cache. A commit after the named sequence is in no checkpoint, so nothing excuses it. So as many of the pages that can
still be read may differ as frames are torn or overwritten, and a page may also match a
newer intact version whose confirmation was torn. `$database` reports the cut log. More
differences are refused. If the power loss destroyed both halves of the footer and left no
trailer of the next commit, nothing shows that the log is obsolete: a torn frame in it then
stops the open, although nothing is missing. The same holds for a file system that shows old
bytes again behind the point where a file was cut and grew.
What this can still delete beside a wrong data file:

- a log with such a footer or frames in which no more of the readable changed pages differ
  than it has torn or overwritten (in a copied chain, also blank) frames. This includes a copied
  chain (only the experimental two- and one-sync checkpoints make one) that another copy of the
  database continued beside a reader, if the only record of its reclaimed, blank slots was cut off
  (all but its first bytes) or overwritten as a whole: nothing then tells these slots from writes
  that a failed sync lost;
- any log in which damage hit the only confirmations of the commits that are missing, while
  the pages of all other commits match;
- a log without one intact confirmation, which is garbage to this check.

When the log is the file's own, the check reads the first frame and the trailers of the
others. Otherwise it reads the whole log and the pages it names, through the streams that the
open already has. A writable open does that once, because it then cuts the log; read-only
opens repeat it until then. A refused open
also leaves the rights of the log as they are.

### Verification

Recovery validates every frame's CRC, salt, and position. It publishes a
transaction only when its confirmation's page count, digest, and commit sequence
match the observed frames. At the first invalid frame or confirmation it stops,
retains the last verified committed prefix, and discards the rest, including later
transactions that might depend on the missing transaction. Partial final frames
and uncommitted trailing frames are also removed. A writable open truncates and
syncs the tail; read-only recovery exposes the same prefix without changing bytes.
Operational I/O exceptions propagate and never trigger checksum-tail truncation.
Explicit rebuild uses the same verifier instead of trusting confirmation bits.

`$database.recoveryDiscardedWalBytes` reports bytes excluded by the last recovery
with a nonempty tail (including incomplete or uncommitted tails).
`$database.recoveryInvalidWalTail` distinguishes a failed integrity check or
partial frame from an intact, unconfirmed tail. It cannot determine whether a
damaged frame belonged to an acknowledged commit. Shared mode retains this
report across its internal engine reopenings for the lifetime of that
`LiteDatabase`/`SharedEngine` instance. A new independent owner starts a new report;
it is not persisted or a process-wide history.

Checkpoint first validates the entire checksummed WAL and its committed
transaction set before changing either file. It then appends a 16 KiB header recovery record and syncs the WAL before
copying pages, syncs all data pages, then writes
and syncs a fresh generation salt in the data header before truncating the WAL.
The recovery record binds a CRC of the preceding WAL. If that redo changes after
data overwrites start, reopening fails before repair or truncation, preserving
both sources instead of exposing a partial checkpoint as healthy data. A valid
header with a newer salt proves publication completed: the obsolete WAL is
compared with the data file and then cut ([above](#logs-of-another-generation)). Stale frames left behind by a crash during truncation cannot match that salt.
Torn headers bootstrap recovery from that verified record. Conversion retains
legacy redo and an independently verified preparation so torn ciphertext or a
torn confirmation cannot publish a partial backup. Read-only recovery preserves
both files. See the [header-publication protocol](header-publication.md) for
ordering, encoding, temporary space, and durability limits.

With `DurableCommits=false`, power loss may lose recent commits, but a partially
present transaction is not recovered. Storage must still honor successful syncs
for the usual durable-commit and checkpoint guarantees. Log storage that rejects
sync as unsupported (#2242) converts and checkpoints in write order without the
log sync: a killed process still recovers, power loss is not covered. After a
power loss, an old part of such a log can survive beside a data file that moved on, and the
open is then refused as a log of another generation. A failed
sync still stops before data is overwritten. On Unix the file sync is issued natively
(`fsync`, or `F_FULLFSYNC` on macOS), because `FileStream.Flush(true)` in released .NET
runtimes reports success for every failed `fsync`.

## Validation

`WalChecksum_Tests` checks missing, torn, reordered, removed, partial, and stale
frames, stale reused slots, confirmation counts, commit-sequence gaps, read-only
recovery, truncation, subsequent writes, and a second open after checkpoint.
`WalPowerLoss_Tests` uses a storage double that persists confirmation while losing
a middle frame, both with opted-out commits and an interrupted durable commit.
`LazyChecksumCutover_Tests` proves bounded header I/O and 32 KiB WAL use on a
500 GiB sparse model. `LazyChecksumMigration_Tests`, `LazyChecksumMarker_Tests`,
and `LazyChecksumCheckpoint_Tests` cover mixed reads, out-of-order conversion,
marker corruption/extension rejection, rollback/page reuse, torn mixed checkpoints,
and explicit rebuild completion, plain and encrypted.
`PageChecksum_Tests` covers known CRC vectors, portable/hardware agreement,
plain/encrypted data damage, legacy WAL recovery, and v8/v9 conversion.
Existing transaction-boundary, slot-reuse, flush-failure, and vector suites cover
interleaved transactions, rollback, ownership, and format monotonicity.
`ChecksumCheckpointCrash_Tests`, `ConversionJournalCrash_Tests`, and
`HeaderJournalFailure_Tests` cover torn headers, every conversion redo write,
failed backup/repair syncs, corrupted recovery copies, journal cleanup, and
file-backed recovery. See the [merge-review test matrix](checksum-merge-review.md).

Run `python3 scripts/test-vector-compatibility.py` to check against NuGet LiteDB
5.0.21 in separate processes. Run `dotnet run --project tools/WalChecksumBenchmarks
-c Release` for warmed single-insert and InsertBulk measurements with production
assemblies, including encrypted files.

### Measurements

Measured on Linux x64 with .NET 8 production assemblies (`TestingEnabled=false`),
baseline `ffc3edfc9`, one warmup and five samples per case. Each document has a
256-character payload; single-insert cases write 1000 documents, and InsertBulk
cases write 10000. Automatic checkpoints are disabled during timing. Tiered
compilation was disabled for the repeated comparison:

```sh
DOTNET_TieredCompilation=0 dotnet run --project tools/WalChecksumBenchmarks -c Release
DOTNET_TieredCompilation=0 dotnet run --project tools/WalChecksumBenchmarks -c Release -- --memory
```

| Storage | Encryption | Operation | Before median (ms) | After median (ms) |
| --- | --- | --- | ---: | ---: |
| File, durable commits | No | 1000 inserts | 5183.71 | 5151.28 |
| File, durable commits | Yes | 1000 inserts | 5254.66 | 5228.41 |
| File, durable commits | No | InsertBulk 10000 | 114.20 | 95.18 |
| File, durable commits | Yes | InsertBulk 10000 | 107.57 | 94.41 |
| Memory | No | 1000 inserts | 41.55 | 43.99 |
| Memory | Yes | 1000 inserts | 70.53 | 55.81 |
| Memory | No | InsertBulk 10000 | 99.42 | 84.77 |
| Memory | Yes | InsertBulk 10000 | 103.53 | 81.99 |

Durable single-insert medians differed by less than 1%. The plain memory case
added approximately 2.4 microseconds per insert. This was a shared host with
substantial scheduling/device variability (the first baseline file run was about
9.2 seconds per 1000 inserts); lower times in other cases are not evidence of a
checksum-related speedup. These numbers exclude one-time legacy conversion and
checkpoint's additional generation-header sync.


### Lazy cutover cost

A paired production comparison against `69db46c9c` used the same 10000-document,
approximately 4.4 MiB fixture, one warmup and five samples, with tiered compilation
disabled. Legacy fixture creation (including resetting byte 31) was outside timing.

| Encryption | Operation | Eager baseline median (ms) | Lazy median (ms) |
| --- | --- | ---: | ---: |
| No | Automatic conversion on open | 53.39 | 40.88 |
| Yes | Automatic conversion on open | 77.91 | 58.55 |
| No | Checkpoint | 27.09 | 26.37 |
| Yes | Checkpoint | 32.96 | 32.17 |

The fixed durability barriers still dominate this small fixture. These timings
are not an estimate for a 500 GiB database. The sparse-stream test proves bounded
cutover I/O without allocating or writing 500 GiB: any access past the physically
stored header throws, while the stream reports that large logical length.
Draining a nonempty legacy WAL remains proportional to its checkpoint workload.

### Earlier eager-conversion measurements (superseded)

The following historical comparison predates lazy conversion; its conversion
cost and temporary-space requirement do not describe the current implementation.
It isolates the header-recovery protocol against checksum
implementation `9c87328e6`, before that protocol was added. It uses durable files,
10000 documents with 256-character payloads (approximately 4.4 MiB allocated),
one warmup and five samples on the same Linux x64 host with production assemblies.
Conversion changes the legacy metadata in place without rebuilding documents.

```sh
DOTNET_TieredCompilation=0 dotnet run --project tools/WalChecksumBenchmarks -c Release -- --maintenance
```

| Encryption | Operation | Before median (ms) | With recovery journal (ms) |
| --- | --- | ---: | ---: |
| No | Checkpoint | 25.99 | 36.76 |
| Yes | Checkpoint | 30.28 | 41.29 |
| No | Automatic conversion on open | 19.58 | 89.40 |
| Yes | Automatic conversion on open | 44.81 | 119.91 |

That implementation wrote and synced a 16 KiB recovery footer even when the preceding
WAL was already synced. Its eager conversion wrote complete legacy redo and used
additional durability barriers before changing data. These shared-host samples
show that cost; they are not a throughput or latency guarantee. That conversion also
required temporary WAL space approximately equal to allocated data plus 24 KiB.

The additional checkpoint preflight was measured separately against `187fac92e`
(header journaling already enabled), with the same maintenance fixture and
production settings:

| Encryption | Checkpoint before preflight (ms) | Checkpoint with preflight (ms) |
| --- | ---: | ---: |
| No | 23.55 | 25.17 |
| Yes | 27.93 | 31.21 |

The extra full WAL read and transaction verification added approximately 1.6 ms
plain and 3.3 ms encrypted in this paired run. Absolute timings varied from the
earlier header-journal run; compare within each table rather than combining
medians from separate runs. Preflight retains transaction summaries, not all page
payloads, and leaves both files unchanged if the live committed set cannot verify.

Binding verified WAL bytes into the checkpoint journal adds another streaming
verification pass. A paired comparison against `295666869`, using the same fixture
and production settings, measured plain checkpoint medians of **24.84 → 27.43 ms**
and encrypted medians of **30.24 → 32.89 ms**. The additional protection cost about
2.6 ms for this 4.4 MiB fixture. Conversion medians were 56.04 → 55.26 ms plain and
77.91 → 80.46 ms encrypted; that binding change did not alter the then-eager conversion protocol.

## Released-engine WAL length compatibility

Automatic checkpoint uses the logical WAL page count, as in 5.0.21: after a
transaction finishes, a positive `CHECKPOINT=N` requests maintenance only when
the WAL contains **more than N pages**. The 64-byte checksum trailers, EOF
alignment padding, encryption preamble and header journal do not count. The
threshold multiplication uses 64-bit arithmetic, including for `int.MaxValue`.
Explicit and close checkpoints retain their existing behavior. The volatile-WAL
override for writable caller streams without a log still checkpoints every commit,
including a single-page commit, independently of the persisted pragma.

For serial transactions appending at most B logical pages each, when every
requested checkpoint can reclaim, the trigger permits at most N+B logical pages
before reclamation. Their frames occupy `(N+B)*8256` bytes, rounded up to 8192 bytes,
plus a temporary 16384-byte header journal (and an encryption preamble if used).
This is a conditional bound, not a hard disk quota: a large/in-flight transaction,
concurrent writers, or snapshots/leases that prevent reclamation can exceed it.
Existing reader backoff, retirement and slot reuse remain in force; `CHECKPOINT=0`
continues to disable automatic and close checkpoints. No barrier is removed.

[`AutomaticCheckpointCadence_Tests`](../LiteDB.Tests/Engine/AutomaticCheckpointCadence_Tests.cs)
checks equality and first-excess-page behavior around the 128-frame alignment
rollover and at the default threshold, large pragmas, plain/encrypted file-backed
recovery, unchanged indexed rows and failure of the triggered checkpoint.

LiteDB 5.0.21 rounds the physical WAL length down to an 8 KiB boundary before
checking the database version, even for read-only open. Flushed checksummed WALs
therefore retain less than 8 KiB of trailing padding. Logical pages still map to
8,256-byte frames; padding is not a frame and is overwritten by the next append.
Recovery also accepts older unpadded checksummed files. Padding does not add
per-page overhead beyond the 64-byte trailer.

The temporary header journal follows aligned padding and includes those bytes
in its WAL binding. Its footer remains aligned too. Before sealing the journal,
padding is written through encryption as plaintext zeroes so the binding is
independent of encrypted blank-page normalization and read chunk sizes. Old
unaligned journal footers remain readable. The format boundary still rejects
old engines; padding prevents their preliminary length check from truncating
acknowledged frames or a sealed recovery footer before that rejection.
