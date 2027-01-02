# Persisted index ordering and runtime compatibility

PR #2924 changes persisted comparison rules. Existing skip lists can produce
incorrect seeks and ranges under the new comparer even though their page layout
is readable. This requires a file-format boundary, not just a package version bump.

New databases use **format v11**, including databases without vectors. Writable
opens of v8/v9/v10 databases automatically migrate their indexes before exposing the
connection. Read-only opens requiring migration fail with instructions to open
writable once, unless the connection sets `legacy index scan=true`: the file then
opens unchanged and queries use full scans instead of its unmigrated indexes (see
[connection-string parsing](connection-string-parsing.md#reading-files-that-await-index-migration-read-only)). `Upgrade=true` retains the separate v7 rebuild/backup path, including
explicit v7 upgrades requested together with `ReadOnly=true`.

## Automatic migration

The engine restores confirmed WAL transactions, validates index chains, evaluates
index expressions from the original BSON documents, and checks all unique keys
with the current comparer. Unique-key collisions or expression errors stop this
preflight before data/WAL mutation. Resolve collisions in the original compatible
environment; migration never silently removes documents.

The engine then durably promotes the persisted data header to v11 **before** any
migration pages enter the WAL. It reorders primary and proven scalar member-path skip lists while preserving
node/data addresses and document index chains, without allocating replacement pages.
It clears and regenerates computed and multikey BSON indexes from documents,
reusing their pages and retaining their sentinels, names, expressions, and uniqueness. This is conservative: a stored
key's type cannot prove that a computed expression or multikey distinctness is unaffected. Sorting old keys alone could permanently
omit values collapsed by the old equality rules. Simple member-path vector indexes
are retained; computed vector indexes are regenerated with their dimensions and
metric because comparison changes can also affect their input expressions.

Released engines' `Update` kept an index node, including the primary key, whenever
the old equality found its key equal to the updated value. That equality rounded
doubles to decimal and read a missing document field as null, so a document can
hold `19.99m`, `{b: null}` or `7.0000000000000009` under a node keyed `19.99`,
`{a: null}` or `7`. Reordering such a stored key would leave the document
unreachable by seek, `FindById` and `Delete`. Before reordering, migration therefore
reads every document with a numeric, document or array key in its primary or
member-path index and compares those keys with the document under the current
comparer. Mismatching documents get all their primary and member-path nodes
regenerated from the document; other key types were already exact under the old
equality and need no document read. Unique checks and the page budget use the
document keys, so collisions exposed by regeneration reject before promotion.

All index changes and the completed ordering revision (header byte 165, currently
3) commit in one transaction. Documents, user version, collation, encryption and
other pragmas are retained. Revision zero means migration is still required,
including after interrupted promotion or an unconfirmed migration transaction.
Old WAL headers cannot lower the file version. Normal transaction WAL replay
publishes either all rebuilt indexes or none; a retry rebuilds from the last
committed documents. The durable version barrier remains after a failed migration.
As with other full-page writes, torn header writes may require explicit recovery.

Migration uses the temporary external sorter and transaction safepoints; it needs
temporary disk/WAL space and can make the first writable open expensive. It does
not create a whole-database backup. Subsequent opens use the revision and comparer
stamp instead of repeating migration. Keep a backup before upgrading production
files, and rehearse large migrations and unique constraints on representative copies.

### Files of revision 1 and 2 (6.0 prereleases)

6.0 prereleases that write v11 or later write revision 1. Older prereleases, like 5.x, write
revision zero and take the migration above. It still refuses a file, without changing it,
when unique keys collide or a key is invalid (longer than 1023 bytes, for example). The changes
below can cause that too: drop the index with the version that wrote the file, or change the
documents. The indexes of a revision 1 file already follow the
current comparer, except for some dates (see below), but an index expression can compute another key now. `FIRST`, `LAST` and
`MATCH`, for example, returned a CLR null when they had no value, and `DISTINCT`, `UNION`
and `EXCEPT` told it apart from a BSON null. An index such as
`COUNT(DISTINCT(MAP($.L[*] => FIRST(@.T[*]))))` can therefore hold outdated keys, and
`DeleteMany` could reach a document through one. An index over the whole document, such as
`KEYS($)`, lacks the keys of every document that existed before the index was created
([#3191](https://github.com/litedb-org/LiteDB/issues/3191)).

Until revision 3 the keys of `DateTime.MinValue` and `DateTime.MaxValue`, also inside documents and
arrays, were local times of the machine that wrote them. In another time zone an index on a plain member,
or the primary key, did not find them. Their key is now the end of the range itself. `EnsureIndex` of 6.0
prereleases also took date keys from local times, so a date in a repeated local hour could get the key of
the other pass, or a date near an end of the range a wrong one. The same prereleases compared dates inside
documents and arrays as local times, so the documents of a repeated hour could be in a wrong order in an index
on such a member, or in the primary key.

The first writable open regenerates every computed and multikey index, and every computed
vector index, from the documents. It uses the preflight, the single transaction and the
recovery described above. In the primary key and in indexes on plain members it compares every key that
is or contains a date with its document, corrects wrong ones in place, and puts an index with a wrong key or a
wrong order in order again. The file version does not change. If no index needs any of this, only the header revision is written.

Until that has happened, queries do not use these indexes, nor one on a plain member with a wrong
date key or a wrong order. To find that out, the first query that would use an index
with dates, and the first change in a collection with such an index, read the documents behind them. This happens again
each time the engine opens the file, which a Shared connection can do for every operation. Queries use other indexes on plain
member paths or scan documents, so results are correct but can be slower. This applies to:

- a read-only open, which needs no writable open first and no `legacy index scan`;
- a rebuild that cannot succeed because unique keys collide, a key is invalid, `LIMIT_SIZE`
  or the disk leaves no room, the log may not be created, a page is damaged or cannot be
  read, or a vector index of the same collection has damaged metadata;
- a Shared connection that only reads and may not write the file or its volume;
- a database opened from a stream whose log is in memory only: no log stream was passed, or a
  `MemoryStream` or `TempStream`. LiteDB does not recognise other streams that keep the log
  in memory; do not pass one. An interrupted rebuild could not be repeated then. If the data stream itself
  is a `MemoryStream` (not a derived class) that can grow, it is rebuilt. It reserves the
  memory first, which can be several times what the rebuild needs.

Nothing of the rebuild is committed and the file opens anyway. A query that would use an outdated index reads
documents instead, so a document that cannot be read makes it fail; `_id = value` and `_id IN values` do not. If the primary key itself
is damaged, a new document whose `_id` is or contains a date is refused, because it could exist already. What was damaged before stays
unusable: operations that need a damaged page fail, and a collection with damaged vector
metadata refuses writes and vector queries.

`SELECT indexRebuildPending FROM $database` is then true, and a writable open also writes a
trace warning with the reason. The next writable open tries again. A Shared connection tries
once in its lifetime, because every operation can open the file again. The remedy depends on
the reason:

- Colliding or invalid keys: change the documents or drop the index. `Rebuild()` fails for
  the same reason. That closes a Direct connection, but the file is unchanged. If only an `_id` is stored
  twice, `Rebuild()` can succeed and keep one of the documents; the other is then only in the backup, and
  `_rebuild_errors` names its `_id`. So delete the one you do not need first.
- No room: raise `LIMIT_SIZE`, use `index migration limit size`, or free disk space.
- Opened from a stream: open the file once by its name, or pass a log stream that is stored
  like the data. Keep that log and pass both again until closing the database has emptied
  the log (an encrypted log keeps one page of 8192 bytes). With the `CHECKPOINT` pragma at 0,
  call `Checkpoint()` before closing. Copy a `MemoryStream` over an array, which cannot grow, into a new `MemoryStream`.
  `Rebuild()` does nothing for a stream; save the database to a file first.
- Writing is not permitted: open the file once where the file, its folder and its volume can
  be written. A Direct connection to a file or volume without write access needs
  `readonly=true`, as before.
- Damaged page or vector metadata: run `Rebuild()`. Make it the first call on a new
  connection, because the first damaged page that is read stops a Direct one. It salvages
  what is readable, so documents or indexes on a damaged page can be missing afterwards. The
  original file stays as the backup, and the `_rebuild_errors` collection lists what was skipped.

A failed write (other than a full disk or a missing permission) or a failed sync still fails
the open. So does a caller's data or log stream with a buffer of its own on a full disk, because
it keeps trying to write what was refused. Until the rebuild has happened, a
unique index checks new keys against its outdated ones: it can reject a key that is
free or accept a duplicate, which then makes the rebuild collide. An `_id` with a wrong key or in a wrong order is still found, if need be by a walk through the primary key (unless one of
its pages is damaged), but blocks
inserting the `_id` that this key stands for.
If two documents have the same `_id` because two machines gave it different keys, `Delete` removes one of them,
`DeleteMany` the ones that meet its condition (only one if that is just `$._id = value`), and an update of either is refused with a duplicate key error.

An `index migration limit size` that does not exceed the stored limit, or is smaller than
the file, is ignored here. Prereleases that only know an older revision refuse the file once it
carries revision 3; they report that its index ordering or collation differs. Open such a
file with the newer version.

Raise the revision again when a change alters stored keys of files a published
version wrote. Changes that ship in the same prerelease share one raise.

### Databases with a finite size limit

Before promotion, migration calculates a conservative page budget for regenerated
indexes, crediting reusable index pages and the valid database free-page list.
Insufficient `LIMIT_SIZE` rejects the open without writing migration changes, so
the original engine can still open a legacy file. Scalar member-path indexes can
migrate at the existing limit because they reorder in place. Only growth is checked:
a migration that needs no new pages succeeds even when the file already exceeds its
`LIMIT_SIZE` (allocation checks the length before adding a page, so a file that
reached its limit is one page above it), and the stored limit is kept.

The error reports an upper-bound budget in bytes. Retry with, for example,
`filename=data.db;index migration limit size=256MB`, or set
`ConnectionString.IndexMigrationLimitSize` / `EngineSettings.IndexMigrationLimitSize`
to that byte budget. The requested limit must be at least the stored limit and
logical database size. This option applies only to pending index migration and
persists the increased `LIMIT_SIZE` in the same successful transaction as the
indexes. It also recovers v11 files left pending by an earlier migration attempt;
failed or unconfirmed transactions do not persist the new limit.

Worst-case skip-list heights make this budget larger than typical actual growth;
empty pages are reused during regeneration. This is a logical file-size check,
not a reservation of physical disk space for database, WAL, or temporary sorting.

## Comparer stamp and runtime changes

Header bytes 92–95 contain a 32-bit compatibility fingerprint covering comparison
options, culture, runtime sort-version/ID, comparison probes, and BSON ordering
revisions. They hold a fingerprint only in files with an ordering revision (byte 165):
5.0.0 to 5.0.5 stored `LIMIT_SIZE` there and later 5.x releases left it. With revision
zero the bytes are ignored, because those indexes are migrated or scanned in any case.
Ordinal comparison has a runtime-independent fingerprint. Unknown nonzero fingerprints are rejected before trailing-page repair or query/write
access, including fingerprints recovered from WAL. They are not silently adopted
as part of automatic legacy migration. The fingerprint is not an integrity check.

Runtimes without sort-version support use zero and validate stored level-zero
ordering on each open after migration. Explicitly requested `AutoRebuild=true`
recovery of a file marked corrupt retains its existing recovery semantics and
backup/error-report behavior. It can run before compatibility rejection.

For a fingerprint mismatch, export with the original compatible engine and import
with this engine. For culture-only differences, an Ordinal rebuild in the original
environment can also prepare a portable file. A rejected connection cannot call
`Rebuild()`. New/migrated v11 files are rejected by 5.0.21 and earlier v8/v9 readers;
do not edit the version byte to bypass that boundary.

## Changed comparisons

- Nested arrays/documents recursively use the execution collation.
- ObjectId timestamp and PID bytes compare unsigned, including across the 2038
  timestamp boundary. Public signed properties retain their raw bits.
- Documents compare case-insensitive field names in canonical ordinal order,
  then corresponding values. Differently named null fields are distinct.
- Mixed numbers compare their exact represented binary/decimal values. Binary64
  `0.1` is greater than decimal `0.1`; exactly represented values such as `0.5`
  remain equal across types. NaN sorts below numbers, and numeric hashes preserve
  exact cross-type equality. Full scans, index seeks and in-memory expressions
  share this comparison (`BsonNumberComparison`), so they select the same documents.

## Validation

Run `python3 scripts/test-index-compatibility.py` to produce real 5.0.21 fixtures
and test current migration, indexed/scan agreement, exact parameterized seeks,
regenerated multikey/computed keys, external sorting, collision nonmutation, and
old-engine rejection. The matrix covers plain/encrypted files, binary/culture
collation, checkpointed data/confirmed WAL, and finite-limit rejection/recovery.
The `Index migration compatibility` CI workflow exchanges these fixtures between
Windows with NLS explicitly enabled and Linux/ICU, in both directions, and checks
cultural string order and seeks after migration. Generated fixtures are not a
substitute for a customer-data migration rehearsal.

`IndexMigration_Tests` also covers v9 vector metadata, low transaction page limits,
updates/deletes after migration, read-only behavior and interrupted promotion.
`IndexCompatibilityValidation_Tests` covers mismatch rejection before tail repair
for data/WAL, plain/encrypted, and read-only/writable combinations. Promotion
failure tests cover caller streams and durable-flush failures through encryption.

Run `python3 scripts/test-index-migration-recovery.py` for abrupt process death and
partial I/O failures using real plain/encrypted files. It interrupts promotion,
unconfirmed WAL, confirmed commit, and checkpoint, then verifies every computed
and multikey lookup, updates/deletes, checkpoint, and read-only reopen in a fresh
process. Partial encrypted writes are injected below encryption. These tests
exercise process failure and partial page writes, not hardware power-loss behavior.

Run `python3 scripts/measure-index-migration.py --documents 100000` for production
assembly measurements of actual 5.0.21 migration with scalar, computed and multikey
indexes, in plain/encrypted files. It reports first-open/checkpoint time, allocated
bytes, peak process working set, final file size and WAL size at open completion,
plus combined database/WAL/temp size sampled every 10 ms (a lower bound on peak
disk use). It also compares numeric
operation costs against 5.0.21. Run it separately from builds using test hooks.

One local Linux/.NET 8 run with tiered compilation disabled, 100,000 documents
and four indexes produced the following measurements (decimal MB):

| File | Source | First open | Peak process memory | Sampled peak disk | Final growth |
| --- | ---: | ---: | ---: | ---: | ---: |
| Plain | 110.0 MB | 5.48 s | 143.8 MB | 204.2 MB | 16 KB |
| Encrypted | 110.0 MB | 5.89 s | 158.1 MB | 204.2 MB | 16 KB |

Both runs allocated about 10.8 GB cumulatively, reclaimed by GC. These numbers
are a reproducible synthetic baseline, not a latency or memory guarantee for
other data or hardware. For 200,000 repeated operations, integer hashing took
4.0 ms with no per-operation allocation (5.0.21: 1.3 ms). Exact double/decimal
comparison of `0.1` took 80 ms and allocated 33.6 MB (5.0.21: 8.0 ms, no
per-operation allocation, but incorrect equality). Mixed numeric hot paths
therefore retain a measurable correctness cost; use representative workload
measurements when sizing an upgrade.
