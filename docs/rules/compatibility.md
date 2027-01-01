# File and persisted-data compatibility

Use this for formats, index encodings, comparers, serialization changes, and upgrades.
The [data-safety requirements](data-safety.md) govern every migration: avoid forced
legacy rebuilds, make transitions atomic and repeatable, and support crash/power-loss
recovery explicitly.

## Establish the boundary

Compatibility includes stored BSON shapes, field/key spellings, comparer ordering,
index keys, WAL records, and query semantics. A file that opens successfully can
still return wrong indexed results. Test old-writer/new-reader and, where supported,
new-writer/old-reader behavior using actual released binaries and persisted files.

Changing numeric ordering, date decoding, dictionary-key formatting, enum-array
representation, or collation can invalidate existing indexes. Compare indexed and
unindexed reads, uniqueness, updates/deletes, and reopen. Either preserve the old
contract or design an explicit version/migration boundary; do not silently stamp
old indexes as compatible.

Code that reads stored documents to write them again, or to generate index keys, must
decode dates as UTC. Local time cannot name every instant: zones repeat hours, and
dates near both ends of the range do not fit. Only index expressions whose result
depends on the kind of a date, such as `HOUR($.t)`, read local dates; `IndexDateKind`
decides. Test such changes with `LocalZone`; CI machines run in UTC and hide the fault.

A date that is read as local time keeps its instant in the `BsonValue` (`FromStoredDate`;
`DateText` for dates in text).
Compare, hash, index and write dates by `UtcInstant` or `StoredUtc`, never by
`AsDateTime.ToUniversalTime()`, and pass the `BsonValue` on instead of its `AsDateTime`.
Generate keys of a caller's document with `CollectionIndex.GetKeys`: they must equal the
keys that the stored document gives when the index is built again.

Use the current branch's format constants and merged design as authoritative.
Version numbers proposed by concurrent PRs can collide. Do not copy an unmerged
feature's format number or migration policy into general repository guidance.

## Published prereleases

Every push to `dev` publishes a prerelease package, so intermediate formats exist
in the wild. The floor for a file written by **any** published LiteDB version,
stable or prerelease, is:

- the current engine opens it correctly (read, migrate, or request its documented
  writable upgrade), **or** refuses it with an actionable error and leaves the
  data file and WAL byte-identical;
- it is never misread, never decoded by a fallback that does not own its format,
  and never modified by an open that is then refused.

Full read and migrate support is promised for stable releases, and for a
prerelease only where a fixture, compatibility script or regression proof names
it. Refusing an unsupported prerelease file is acceptable; misreading it or
changing its bytes is a defect. The nightly **Published-package compatibility**
workflow (`scripts/test-prerelease-compatibility.py`) writes plain/encrypted,
clean/dirty-WAL files with the newest prereleases and the latest stable package
and opens them with the current engine; a scheduled failure opens an issue.

## Vector File Compatibility
BSON-only new files use v11; Auto compact files use v12 (v10 introduced checksums). Writable opens migrate v8/v9/v10 indexes;
read-only opens requiring migration must request a writable open first. Validate
unique keys before mutation, durably promote the data header before migration WAL
writes, and commit every rebuilt index with ordering revision byte 165. Rollback,
WAL replay, and checkpoint must never downgrade the version. Re-evaluate secondary
computed/multikey keys from documents, since old equality can have omitted keys.
Reorder proven scalar member-path indexes in place to preserve page capacity.
Reuse empty computed-index pages within their own index during regeneration;
do not expose transaction-deleted pages to other snapshots. Preflight finite
LIMIT_SIZE before promotion. Explicit IndexMigrationLimitSize increases are
transaction-local until migration commits, including retries of pending v11 files. Preserve
simple member-path vector indexes and rebuild computed vector expressions.
`Upgrade=true` continues to rebuild v7 files before applying read-only access.
Durable flushes must reach the underlying file through encryption and caller-stream
wrappers. Run `python3 scripts/test-index-compatibility.py` and
`python3 scripts/test-vector-compatibility.py`, including encrypted files.
Run `python3 scripts/test-index-migration-recovery.py` for real process-death and
partial encrypted I/O recovery. Cross-runtime CI must exchange legacy fixtures
between Windows/NLS and Linux/ICU; same-host tests do not cover that transition.
A change to what an index expression computes needs a raised ordering revision as well:
revision 2 regenerates only computed, multikey and computed vector indexes of revision 1
files (#3191). Queries must not use these indexes while the revision is behind, and a
revision 1 file whose rebuild fails must still open.
See `docs/collation-runtime-compatibility.md` and `docs/vector-query-compatibility.md`.

Format v10 introduced data-page and WAL checksums; v11/v12 retain their layout.
MVCC reclamation lazily publishes v13 before writing retirement witnesses. Writable v8/v9 opens
recover/checkpoint and sync the legacy WAL, then durably publish v10 with Mixed
data-page coverage. The legacy WAL is drained completely before conversion, or the open is
refused (`LOCK_TIMEOUT`) with both files unchanged while a shared reader may still read it;
never discard what a lease-aware checkpoint left. Legacy WAL pages carry no checksum: a
committed page must be a page of its type within the bounds the data file, the log and its
committed headers allow, and a committed header must carry the data header's creation time,
or the open fails with `INVALID_DATABASE` without changing either file. A
legacy header beside checksummed WAL frames fails the open without changing either file.
Classify the first plaintext WAL page as soon as its header through byte 31 exists:
a missing/partial checksum trailer or damaged CRC must not bypass the format gate.
Use logical length so an incomplete encrypted preamble remains recoverable. A short
initial tail needs an identifiable page header (including plausible page bookkeeping)
before byte 31 is a format marker; encrypted torn-intent garbage must remain recoverable. Require
marker 00 on every page observed by legacy recovery, including later unconfirmed
pages and marked slots whose first 16 bytes look blank. Inspect identifiable partial
page headers before trimming; arbitrary non-page garbage tails retain legacy torn-tail recovery.
Refuse ambiguous non-legacy markers before bookkeeping, replay, tail trimming or checkpoint and
preserve both files on repeated opens. A legacy/modern mismatch is corrupt-input
coverage (for example, a data-only restore plus a truncated WAL); it is not evidence
that an ordinary crash on sync-honoring storage can produce that pair. See
[the format guards](../../LiteDB.Tests/Regressions/ConvertedWalFormat_Tests.cs).
Cutover backs up only the header (32 KiB temporary WAL);
ordinary writes/checkpoints lazily checksum old pages. Byte 31 is 00 for legacy,
A5 for checksummed, and FF reserved for a future globally promoted file format.
Unknown markers fail closed. Only Mixed non-header pages at or below the
checksum-validated LegacyLastPageID may be legacy. Header bytes 160..164 store
coverage and the boundary; new/rebuilt files use Complete. Released v5 engines wrote
only ordinary indexes (IndexType 0) and left stale index-entry bytes after the index
list on DropIndex; every vector-index writer, v8 prereleases included, stores the vector
section right after the list. Read a collection page's vector section only when the page
lists a vector index (IndexType 1). Keep coverage Mixed
conservatively until explicit rebuild; there is no background migration.
If a declared vector section is CRC-valid but cannot be decoded or fails its
index-slot/dimension/metric checks, retain that damaged state. Current ordered files
must refuse queries with a vector target (`TopKNear`, `WhereNear`) and every write
to that collection with rebuild guidance, leaving the files unchanged. Scalar
`VECTOR_SIM` predicates mean cosine distance and stay in the ordinary filter
pipeline. When the section decodes and names exactly the declared indexes, entries
that pass their own checks stay available to rebuild. Legacy or unmigrated files
keep the 5.0.21 stale-tail tolerance and use the migration/rebuild path, and their
read-only opens refuse queries with a vector target the same way.
Read-only legacy opens requiring ordering migration reject without changing bytes. `Upgrade=true`
continues to rebuild v7 files before applying read-only access. Data checksums use
bytes 14..17 (the unused persisted transaction ID); WAL frames append 64 plaintext
metadata bytes and keep logical 8192-byte page addresses. Rotate the WAL salt only
after checkpointed data is durable and before recycling log positions. Never
rewrite an unconfirmed slot before the latest confirmation. Recovery validates
frame CRCs, transaction counts/digests, and commit sequence before publishing;
rebuild must use the same verifier. Flushes must reach the underlying file through
encryption, caller-stream, and checksum wrappers. Run
`python3 scripts/test-vector-compatibility.py` for legacy read-only compatibility,
automatic conversion, and old-engine rejection, including encrypted files.
See `docs/page-and-wal-checksums.md` and `docs/vector-query-compatibility.md`.
Run `LiteDB.Fuzz` targets `checksum-page,checksum-wal,checksum-migration,checksum-crash`
for format/recovery changes. Keep their pinned input/trace corpus replayable. The
short daily CI campaign uses three minutes per platform; longer local campaigns
can put artifacts under `/dev/shm` to avoid sustained physical disk writes.
Checksum oracles must verify complete document payloads and secondary-index
results, not merely successful open or row counts. CRC-valid malformed metadata
must be tested separately from random bit corruption.
Header overwrites require a synced WAL recovery footer; recover it before the
primary-header checksum gate, and sync repairs before removing the footer.
Conversion keeps legacy header redo: durably publish its intent before writing backup
pages, sync redo before preparation, and sync preparation before confirmation.
Incomplete encrypted redo can look confirmed, so never feed it to legacy replay
without checking the intent/preparation records. Keep read-only recovery byte
preserving. See `docs/header-publication.md` and the crash-boundary tests.

Checkpoint must verify the entire checksummed WAL and match its confirmed
transaction IDs to the live committed set before changing either file. Per-frame
validation during copying alone can certify a partial transaction before a later
read fails. Hold the exclusive lock across validation and copying, and retain
summaries rather than buffering all WAL page payloads.
The header journal binds the preceding WAL bytes. A sealed legacy footer does not
bind pages appended after it: preflight every replayable complete page and identifiable
partial tail before repairing the primary header. Prefer a valid sealed footer over its
prepared record when a partial append leaves both discoverable. Exclude validated
journal-owned torn conversion records; preserve intent-only and published-header recovery. Before repairing or removing
it, verify that binding unless a validated newer header salt proves checkpoint
publication completed. Never discard damaged redo needed by partial data writes.
Keep the last nonempty recovery report across SharedEngine reopenings; distinguish
invalid/partial WAL tails from intact unconfirmed tails in `$database` diagnostics.

## Upgrades from v4

A v4 upgrade keeps or reports every document. For duplicate keys see
[the rules](../v4-upgrade-duplicates.md): the v7 reader must return documents in the order of the v4 `_id` index, because
the first copy is kept, and chunks must follow the file id that was kept. Names and index expressions that the current
version refuses or reads differently follow [these rules](../v4-upgrade-names.md): the same file always gives the same
names, two names never become one, and an index that cannot be created or stored is left out and reported. A rebuild of a v5 file still fails on a duplicate.

## Compact Document Storage
`CompactStorageMode.Auto` writes compact documents when beneficial and lazily
promotes v11 files to v12. Earlier writable formats first migrate checksums and indexes.
`Legacy` writes BSON but retains v11 checksums and index ordering; it is not an
old-engine downgrade. Header promotion uses the synced checksum recovery journal.
Route DataBlock reads
through `DocumentStorageCodec`, never public BSON alone. Schema pages belong to
the collection transaction; read-version catalog caches must be cleared when WAL
versions reset. Run `python3 scripts/test-compact-compatibility.py` alongside the
vector compatibility script. See `docs/compact-document-storage.md` for layout,
bounds, BSON rebuild options, and benchmark results.

Modern header-journal recovery validates the original primary before selecting a
replacement header. Intact recognizable legacy/unsupported formats (including the
v4/v7 layout and raw encrypted preamble) refuse before repair or WAL truncation.
A checksum-valid modern primary retains its own authority; conflicting creation
identity refuses without changing either file. A checksum-invalid primary cannot
supply trustworthy creation time or generation salt: partial plaintext or AES
ciphertext tears can produce plausible but wrong values. Its recovery requires
the validated journal backup/footer, nonzero journal generation, verified WAL
frame generations, checksums and transaction witnesses, and bound physical WAL
prefix, even when modern format or matching salt bytes survive. See
[modern journal pair tests](../../LiteDB.Tests/Regressions/ModernHeaderJournalPair_Tests.cs),
[generation tests](../../LiteDB.Tests/Regressions/JournalRecoveryGeneration_Tests.cs),
[288-case tear matrix](../../LiteDB.Tests/Regressions/Review3137gMatrix_Tests.cs) and
[repeated torn repair tests](../../LiteDB.Tests/Engine/PromotionJournalAuthority_Tests.cs).
This assumes ordered per-file torn writes with the durable journal retained.
Ordinary data/index pages carry no database identity; their CRCs validate only
page bytes. WAL salts bind the WAL to the journal, not the primary. As on dev,
a substituted primary plus damaged identity is not authenticated. Refusing such
input solely from plausible fields of its damaged header would also refuse valid
same-database recovery. No arbitrary-substitution or device-reset guarantee is made.

Documents nested beyond the write limit exist in 5.0.21 and v4 files and must open,
migrate, read and rebuild; see
[deep document tests](../../LiteDB.Tests/Regressions/LegacyDeepDocument_Tests.cs).

## Migration and failure questions

Answer these in a format-changing PR. Atomicity, retry, and crash/power-loss behavior
require tests; document any remaining validation gaps explicitly:

- Is conversion automatic or opt-in, and what happens on read-only open?
- Is it a header change, lazy conversion, index rebuild, or full rewrite? Can
  old/new representations coexist, including mixed shapes in one collection?
- What disk space, I/O, memory, and startup time are required? Test `LIMIT_SIZE`,
  preallocated files, encryption, custom collation, and insufficient capacity.
- What happens at each partial write, failed durable flush, rename, replacement,
  and repeated crash during recovery? Can reopening resume or recover a complete
  state? What artifacts must remain available for recovery?
- Which old readers reject the new state? Does any partial marker or corrupt
  modern header incorrectly fall back to legacy decoding?

Do not substitute ordinary `Flush()` for durable flush after an error and retain
the same durability claim. A successful reopen is not a power-loss test. When
testing large logical files, use sparse/fault-model streams or bounded fixtures
instead of writing hundreds of gigabytes to the developer's disk.

See [storage ownership](storage-ownership.md) for data/WAL replacement and
[validation](validation.md) for independent crash and compatibility oracles.

## MVCC retirement

Never clear a checksummed committed frame without a durable retirement witness.
The header binds the witness-chain root and minimum confirmed sequence. Retain
original frame contributions and confirmation proofs; recovery and rebuild must
share the verifier. Witness publication requires durable sync without fallback.
Remove/sync the WAL-bound header journal before clearing or reusing payloads.
Keep per-transaction page positions increasing across safepoints even when a
checkpoint introduces earlier holes. Only full checkpoint can clear the root and
rotate salt after all data is durable. A rooted v13 data file requires its WAL.
Run the `mvcc-retirement` target, corruption tests and separate-process MVCC suite.
See [retirement format](../mvcc-retirement-format.md).

Released-file corpus: see [legacy file validation](../legacy-file-validation.md).
Run `python3 scripts/test-release-compatibility.py` for every stable v5 package and v4 upgrade coverage, including read-only inspection, direct writes, rollback and reopen.
