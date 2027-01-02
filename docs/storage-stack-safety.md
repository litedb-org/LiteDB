# Storage stack safety acceptance map

This maps the persistent invariants of the v10 checksum, v11 index-ordering,
v12 compact-storage and v13 WAL-retirement layers to executable checks. It is an
acceptance map, not a record of passing runs. Merge evidence must identify the
tested revision, configuration, platform and results; a parent-layer result does
not establish that a dependent layer preserves the same invariant. The
[data-safety gate](rules/data-safety.md) and
[validation rules](rules/validation.md) apply to the complete integrated stack.

## What the oracles establish

Recovery checks must compare complete expected documents, including nested values,
types and payload bytes, rather than just record counts or a generation field.
Secondary-index checks compare expected keys and result sets, including absent old
keys. Where a particular plan matters, tests assert index selection; comparing two
queries that both scan documents would not validate a persisted index.

Untouched collections and unrelated-file sentinels detect collateral changes.
Read-only tests compare both data and WAL bytes before and after inspection,
including rejection paths. Writable recovery is followed by another open, and
completed migrations/checkpoints are retried to check repeatability. These are
separate checks: a successful open, valid page CRC, or unchanged document count is
not a substitute for logical consistency or byte preservation.

Fuzz targets retain generated decisions and input/trace hashes for replay. Their
models, raw integrity checks and failure-artifact policy are described in the
[fuzz runner](../LiteDB.Fuzz/README.md) and
[oracle audit](../LiteDB.Fuzz/REVIEW-AUDIT.md). Not every target uses every oracle;
the focused suites below define the relevant assertions.

## v10: checksums, WAL proofs and header publication

Design: [page and WAL checksums](page-and-wal-checksums.md),
[header publication and recovery](header-publication.md).

| Invariant | Discriminating evidence |
| --- | --- |
| A valid frame CRC does not make an incomplete transaction committed. Frame identity, generation, count/digest and confirmation sequence must agree. | [WalChecksum_Tests](../LiteDB.Tests/Internals/WalChecksum_Tests.cs), [WalPowerLoss_Tests](../LiteDB.Tests/Internals/WalPowerLoss_Tests.cs), [WalTransactionBoundary_Tests](../LiteDB.Tests/Internals/WalTransactionBoundary_Tests.cs); `checksum-wal`, `wal`, `power-loss`. |
| No commit is written behind a torn frame. A failed write that may leave one (an overwrite of a slot, an append whose truncation failed or had to keep a header journal, a checkpoint's own WAL writes) stops the engine before the WAL writer is released, whatever the exception type; a failed append that was truncated releases its position, so the next append rewrites the slot. A caller stream other than a `MemoryStream` may hold frames after their write returned (a `BufferedStream`): a failure while it may still hold a frame of the batch stops the engine until the batch's final flush succeeded, and a reader's access first flushes what it holds for the writer and hands a failure there to the writer, whose batch fails. Such a stream is flushed once per batch and per sync, not per page. A transaction whose safepoint write failed only rolls back (reads included), and a format promotion that fails with its header journal outstanding stops the engine. The stop is terminal: the engine writes and syncs nothing more (except after a failed sync, see the row on that), every later call throws the original failure, and a cold reopen recovers exactly the acknowledged commits. A transaction's own WAL slot that a `$dump`/`$page_list` snapshot still pins is not rewritten: the new version is appended. | [TornSlotRewrite_Tests](../LiteDB.Tests/Regressions/TornSlotRewrite_Tests.cs) (a commit forced into the window after the writer's release); [TornWalAppend_Tests](../LiteDB.Tests/Regressions/TornWalAppend_Tests.cs) (half-written frames, complete frames whose write reported failure, a BufferedStream and a stream that tears a held frame at the next write or the flush); [SharedBufferedLogStream_Tests](../LiteDB.Tests/Regressions/SharedBufferedLogStream_Tests.cs) (a reader in the window after a frame write, with an I/O, a non-I/O and no failure); [CallerStreamFlushCost_Tests](../LiteDB.Tests/Regressions/CallerStreamFlushCost_Tests.cs) (flushes per commit and checkpoint, not per page); [CheckpointFailureWindow_Tests](../LiteDB.Tests/Regressions/CheckpointFailureWindow_Tests.cs) (failed retirement records; the journal guard behind the stop; the engine is closed); [FailedSafepointWrite_Tests](../LiteDB.Tests/Regressions/FailedSafepointWrite_Tests.cs); [FailedPromotionJournal_Tests](../LiteDB.Tests/Regressions/FailedPromotionJournal_Tests.cs); [DurabilityPolicy_Tests](../LiteDB.Tests/Regressions/DurabilityPolicy_Tests.cs) (another thread's explicit transaction after the failure); [DumpPinnedWalSlot_Tests](../LiteDB.Tests/Regressions/DumpPinnedWalSlot_Tests.cs). |
| Legacy checksum cutover is bounded and repeatable; mixed page coverage cannot become permission to ignore damaged checked pages. | [LazyChecksumCutover_Tests](../LiteDB.Tests/Internals/LazyChecksumCutover_Tests.cs), [LazyChecksumMigration_Tests](../LiteDB.Tests/Internals/LazyChecksumMigration_Tests.cs), [LazyChecksumMarker_Tests](../LiteDB.Tests/Internals/LazyChecksumMarker_Tests.cs); `checksum-page`, `checksum-migration`. |
| An in-place checkpoint or invalid-state header marker requires durable WAL and journal bytes even when ordinary commit sync has degraded. A failed sync must stop before data overwrites, preventing mixed old/new documents and stale indexes. Storage that answers "cannot sync" (#2242) proceeds in write order without a power-loss claim, as before #2818, and never reuses reclaimed WAL slots; a fresh engine syncs the raw log once before it first reuses a slot found at open. | [CheckpointDurability_Tests](../LiteDB.Tests/Internals/CheckpointDurability_Tests.cs) rejects the padding and journal barriers on an I/O error, tests already-degraded and opted-out commits, checks zero data writes and stopped subsequent writes, and recovers both cached and durable images; [Issue2242_UnsyncableLog_Tests](../LiteDB.Tests/Issues/Issue2242_UnsyncableLog_Tests.cs) and [MvccUnsyncableLog_Tests](../LiteDB.Tests/Internals/MvccUnsyncableLog_Tests.cs) cover conversion, promotion, checkpoint, retirement and slot reuse on a log that never syncs. |
| A failed sync ends what the cache proves. The system may count the written bytes as clean, so a reopen reads them, recovery accepts them, and a later successful sync does not cover them. The engine whose sync failed writes them again before it closes: of the log everything after the last confirmation that one of its syncs covered, and slots reused before it; of the data file a published header under its journal, or a new file's header; of an encrypted file also the hidden page that its creation wrote. Frames that a sync of this engine confirmed are never overwritten, because a torn write may damage them; before its first successful sync an engine cannot tell and writes the whole log again. While a grouped sync runs beside one by the log's writer, the system reports a loss to only one of them: the writer waits for the end of the grouped one, which decides about both, before it overwrites anything. One that ended before the other began stands. A process that is killed between the failed sync and this write leaves a published header that only the cache may have: the next open writes it again before it removes the journal. Best effort: other bytes of such a process, or a system that drops data without reporting it to any sync, are not covered. Opening an encrypted file for reading or writing syncs it only when that open wrote its first pages, so it cannot take the report from the writer. An open that recovers a log, in Shared mode after a killed process or under a header journal, does sync it; when that sync fails, it writes the log again like any other engine. Of a caller's streams only a `FileStream` is handled. A database without a checkpoint has its data file synced before the first commit of an engine that did not create it. | [FailedSyncReopen_Tests](../LiteDB.Tests/Internals/FailedSyncReopen_Tests.cs) fails each device sync in turn on a model that keeps the cache and forgets the dirty bytes, reopens, commits, and opens the durable image: plain, encrypted, and with two syncs per checkpoint. [UnsyncedLogRewrite_Tests](../LiteDB.Tests/Internals/UnsyncedLogRewrite_Tests.cs) covers the grouped sync beside the writer's, and [Issue2821FailedSync_Tests](../LiteDB.Tests/Issues/Issue2821FailedSync_Tests.cs) database files, slots used again, and readers of encrypted files. |
| A modern journal refuses positively identified v4/v7 signatures or raw encryption preambles, and 5.x layouts established by a full legacy header prefix plus independent collection/index/data page headers across the primary. Any modern non-header page defeats the 5.x classification; missing header markers alone prove nothing. Unsupported versions refuse only with a valid header CRC. Valid matching modern headers retain authority; other checksum-invalid headers use verified journal-only authority (validated backup/footer, nonzero salt, WAL generations/checksums/transaction witnesses and bound physical WAL prefix). Substitution plus damaged identity remains unauthenticated. A full stale pre-cutover header over an entirely legacy body is byte-indistinguishable from a released 5.x primary and refuses: one residual structural class, four tested password/access combinations, separate from all 380 recoverable tear states. | [ForeignPrimaryJournal_Tests](../LiteDB.Tests/Regressions/ForeignPrimaryJournal_Tests.cs), [format evidence and residual boundaries](../LiteDB.Tests/Regressions/PrimaryFormatEvidence_Tests.cs), [four minimal repros](../LiteDB.Tests/Regressions/Review3137i_Tests.cs), [380-state matrix](../LiteDB.Tests/Regressions/Review3137iMatrix_Tests.cs), [288-state matrix](../LiteDB.Tests/Regressions/Review3137gMatrix_Tests.cs), [260-state matrix](../LiteDB.Tests/Regressions/Review3137eMatrix_Tests.cs); [PromotionJournalAuthority_Tests](../LiteDB.Tests/Engine/PromotionJournalAuthority_Tests.cs) retains recovery after identity erasure and two torn repairs. |
| Torn header publication and interrupted repair retain usable recovery evidence. A second interruption must not destroy an unsealed intent or the selected repair journal. | [ChecksumCheckpointCrash_Tests](../LiteDB.Tests/Internals/ChecksumCheckpointCrash_Tests.cs), [HeaderJournalFailure_Tests](../LiteDB.Tests/Internals/HeaderJournalFailure_Tests.cs), [ConversionJournalCrash_Tests](../LiteDB.Tests/Internals/ConversionJournalCrash_Tests.cs), [ConversionIntentRecovery_Tests](../LiteDB.Tests/Internals/ConversionIntentRecovery_Tests.cs); `checksum-crash`, `recovery`. |
| Interrupted encrypted WAL creation may complete only a validated empty preamble. Salt/check-prefix bytes survive repeated interruption; wrong passwords, foreign bytes and existing payloads must not be reinitialized. | [EncryptedWalCreation_Tests](../LiteDB.Tests/Internals/EncryptedWalCreation_Tests.cs) exercises physical write cuts, repeated completion, real files, read-only/rebuild inspection and rejection preservation. [EncryptedWalCreationFailure_Tests](../LiteDB.Tests/Internals/EncryptedWalCreationFailure_Tests.cs) rejects each preamble sync with I/O and unsupported-sync errors. |

## v11: persisted index ordering

Design: [index migration and runtime compatibility](collation-runtime-compatibility.md).

| Invariant | Discriminating evidence |
| --- | --- |
| Migration preserves documents and regenerates affected expression/multikey results under the current comparer. Unique collisions, invalid keys and insufficient capacity reject before publication. | [IndexMigration_Tests](../LiteDB.Tests/Engine/IndexMigration_Tests.cs), [IndexMigrationPreflight_Tests](../LiteDB.Tests/Engine/IndexMigrationPreflight_Tests.cs), [IndexMigrationCapacity_Tests](../LiteDB.Tests/Engine/IndexMigrationCapacity_Tests.cs), [IndexMigrationVectorCapacity_Tests](../LiteDB.Tests/Engine/IndexMigrationVectorCapacity_Tests.cs); `index` and the separate-process compatibility probes below. |
| The version barrier precedes migration WAL, and all indexes plus the completed ordering revision commit together. Retrying a migration after another power loss preserves the original logical database. | [IndexMigrationPowerLoss_Tests](../LiteDB.Tests/Engine/IndexMigrationPowerLoss_Tests.cs) uses the checked-in [LiteDB 5.0.21 fixture](../LiteDB.Tests/Resources/IndexMigration_5_0_21.zip), not a current file with only its version byte changed. It captures migration/checkpoint fault images and interrupts recovery again, with plaintext/encryption, complete payloads, independently ordered ObjectIds, computed/multikey index plans and an untouched collection. |
| Process termination and I/O failure during real-file migration remain recoverable. Pending migration is not silently treated as read-only success. | [IndexMigrationRecovery_Tests](../LiteDB.Tests/Engine/IndexMigrationRecovery_Tests.cs), [IndexMigrationPowerLoss_Tests](../LiteDB.Tests/Engine/IndexMigrationPowerLoss_Tests.cs), [test-index-migration-recovery.py](../scripts/test-index-migration-recovery.py). |
| Files of ordering revision 1 or 2 (6.0 prereleases) regenerate only computed indexes and correct date keys and their order in the others, once. Before that, and when it cannot succeed, nothing of it is committed, the file opens and queries do not use outdated indexes. A read-only open changes no byte. Power loss at any write leaves every document and a recoverable migration. | [ComputedIndexMigration_Tests](../LiteDB.Tests/Engine/ComputedIndexMigration_Tests.cs), [ComputedIndexMigrationFaults_Tests](../LiteDB.Tests/Engine/ComputedIndexMigrationFaults_Tests.cs), [ComputedIndexMigrationStorage_Tests](../LiteDB.Tests/Engine/ComputedIndexMigrationStorage_Tests.cs), [ComputedIndexMigrationStreams_Tests](../LiteDB.Tests/Engine/ComputedIndexMigrationStreams_Tests.cs), [ComputedIndexMigrationRefusal_Tests](../LiteDB.Tests/Engine/ComputedIndexMigrationRefusal_Tests.cs), [RepeatedLocalHour_OutdatedDates_Tests](../LiteDB.Tests/Engine/RepeatedLocalHour_OutdatedDates_Tests.cs), [RepeatedLocalHour_PendingDates_Tests](../LiteDB.Tests/Engine/RepeatedLocalHour_PendingDates_Tests.cs), [RepeatedLocalHour_PendingIds_Tests](../LiteDB.Tests/Engine/RepeatedLocalHour_PendingIds_Tests.cs), [RepeatedLocalHour_DateLimits_Tests](../LiteDB.Tests/Engine/RepeatedLocalHour_DateLimits_Tests.cs): v11/v12/v13, plaintext/encryption, clean and outstanding WAL, Direct and Shared, damaged pages, colliding keys, full databases and disks, refused writes and failed syncs, caller streams. |

Migration may rewrite indexes and require temporary sort/WAL capacity; it does not
require rewriting all documents. Read-only access can reject a pending migration
without changing its sources. Locale-sensitive ordering still requires the
runtime/collation coverage described in the design document.

## v12: compact documents and schema persistence

Design: [compact document storage](compact-document-storage.md).

| Invariant | Discriminating evidence |
| --- | --- |
| v12 publication precedes schema/compact WAL bytes. Interrupted promotion and repeated repair preserve complete BSON/compact contents and indexes. | [CompactPromotionPowerLoss_Tests](../LiteDB.Tests/Engine/CompactPromotionPowerLoss_Tests.cs), [CompactPromotionRecovery_Tests](../LiteDB.Tests/Engine/CompactPromotionRecovery_Tests.cs), [CompactPromotionFileRecovery_Tests](../LiteDB.Tests/Engine/CompactPromotionFileRecovery_Tests.cs); `compact-crash`, `compact-power-loss`. |
| Schema and document changes are transactional through catalog rollover, drop/reuse, rollback, safepoints and reopen; mixed representations remain readable. | [CompactSchemaRecovery_Tests](../LiteDB.Tests/Engine/CompactSchemaRecovery_Tests.cs), [CompactStorageFault_Tests](../LiteDB.Tests/Engine/CompactStorageFault_Tests.cs), [CompactStorageSnapshot_Tests](../LiteDB.Tests/Engine/CompactStorageSnapshot_Tests.cs), [CompactBsonRebuild_Tests](../LiteDB.Tests/Engine/CompactBsonRebuild_Tests.cs); `compact-storage`. |
| Compact encoding preserves BSON admission limits and cannot truncate a vector dimension into its UInt16 field. A rejected oversized vector cannot publish earlier documents or schemas from the failed transaction. | [CompactVectorBounds_Tests](../LiteDB.Tests/Engine/CompactVectorBounds_Tests.cs) checks oversized and maximum-length vectors at root/nested/array positions, encrypted/plain real-file reopen, complete committed payloads and secondary-index results. [CompactStorageAdmission_Tests](../LiteDB.Tests/Engine/CompactStorageAdmission_Tests.cs), [CompactCodec_Tests](../LiteDB.Tests/Engine/CompactCodec_Tests.cs), and `compact-codec` cover additional size/layout admission. |

Changing write mode does not convert existing documents. Explicit BSON rebuild
retains current checksum/index semantics; it does not restore compatibility with
released v8/v9 engines.

## v13: snapshot checkpointing and retirement

Design: [snapshot checkpointing](mvcc-checkpoint.md),
[retirement witnesses and header root](mvcc-retirement-format.md).

| Invariant | Discriminating evidence |
| --- | --- |
| Checkpoint must share the current transaction-header monitor after WAL recovery or legacy checksum migration replaces the header object. A durable commit cannot be validated before its index publication completes. | [MvccRecoveredCommitLock_Tests](../LiteDB.Tests/Internals/MvccRecoveredCommitLock_Tests.cs) pauses after durable WAL write and before index confirmation, then requires checkpoint to wait. It covers recovered/legacy/checkpointed states, ordinary/header-changing commits, encryption and storage modes. |
| Every live snapshot retains its page floors, including unvisited pages and offsets already resolved by another process. Unknown lease state cannot permit reclamation. | [MvccCheckpoint_Tests](../LiteDB.Tests/Internals/MvccCheckpoint_Tests.cs), [MvccReclamationRace_Tests](../LiteDB.Tests/Internals/MvccReclamationRace_Tests.cs), [MvccSharedRegistry_Tests](../LiteDB.Tests/Internals/MvccSharedRegistry_Tests.cs), [MvccSharedProcess_Tests](../LiteDB.Tests/Internals/MvccSharedProcess_Tests.cs), [MvccReclamationProcess_Tests](../LiteDB.Tests/Internals/MvccReclamationProcess_Tests.cs); `threaded-snapshot`, `concurrent`, `transaction-gate`, `cursor-handoff`. |
| Shared mode keeps pre-v13 costs and cleanup: writes while the same thread iterates a leased reader reuse one engine, the last leased reader's disposal checkpoints away the WAL, and a reader that cannot register a lease streams under the mutex. The pin's mutex is owned by a holder thread, never by the iterating thread, so disposing a reader or the engine on another thread, the owner thread exiting, or the owner idling ends it; other threads and processes are never blocked by an idle pin. No mutex recursion leaks, including when an explicit transaction runs inside the iteration. | [SharedReaderWrites_Tests](../LiteDB.Tests/Engine/SharedReaderWrites_Tests.cs) counts engine opens and checks WAL removal plus a data-file-only copy, plain and encrypted; [SharedReaderPin_Tests](../LiteDB.Tests/Engine/SharedReaderPin_Tests.cs) ends pins from other threads, after an await, by owner exit and by the idle limit, including for another process; [SharedReaderModel_Tests](../LiteDB.Tests/Engine/SharedReaderModel_Tests.cs) and [MvccCursorModel_Tests](../LiteDB.Tests/Internals/MvccCursorModel_Tests.cs) compare held readers across partial checkpoints with an independent model. |
| A durable root and witness chain authorize retirement without weakening complete-transaction proofs. Malformed metadata, unwitnessed damage and missing required commits fail before destructive tail cleanup. | [MvccRetirementCrash_Tests](../LiteDB.Tests/Internals/MvccRetirementCrash_Tests.cs), [MvccRetirementCorruption_Tests](../LiteDB.Tests/Internals/MvccRetirementCorruption_Tests.cs), [MvccSafepointRetirement_Tests](../LiteDB.Tests/Internals/MvccSafepointRetirement_Tests.cs); `mvcc-retirement`. Retain the v10 missing-frame/count/digest/sequence-gap tests as well. |
| Full checkpoint from an already published/reused retirement generation clears the root and rotates salt only after durable data. Lost truncation, torn data/header writes, failed syncs and two torn repairs remain recoverable. | [MvccRootedCheckpoint_Tests](../LiteDB.Tests/Internals/MvccRootedCheckpoint_Tests.cs), shared [scenario/oracle](../LiteDB.Tests/Internals/MvccRootedCheckpointScenario.cs), and `mvcc-checkpoint` start with an asserted nonzero root, compare full payloads/indexes/untouched data, verify read-only byte preservation, and check root/WAL removal and salt rotation on retry. |

## Separate-process format boundaries

Rejection must preserve both the data file and WAL, including their existence and
length where checked. Checking only an exception can miss an older reader trimming
the WAL before rejecting the header. Use real predecessor assemblies; a current
binary configured to reject a version does not exercise predecessor startup I/O.

| Probe | Boundary exercised |
| --- | --- |
| [test-vector-compatibility.py](../scripts/test-vector-compatibility.py) | Released LiteDB 5.0.21, legacy conversion/vector boundaries and newer-format rejection. |
| [test-v9-compatibility.py](../scripts/test-v9-compatibility.py) | Actual v9 predecessor creates vector/scalar indexes and clean/dirty WAL; current migrates through checksums/index ordering, compact writes and rooted v13 retirement. Full payloads, vector self-neighbors, scalar plans/results, reopen and v9 rejection preserve the bridge across all layers, plain/encrypted. |
| [test-index-compatibility.py](../scripts/test-index-compatibility.py) | Released 5.0.21 creates genuine old indexes; current migrates/verifies them and the released reader refuses the promoted format. A first open that is killed while it drains the 5.0.21 WAL, further 5.0.21 commits and the next open keep every commit. |
| [test-compact-compatibility.py](../scripts/test-compact-compatibility.py) | Released legacy fixtures, mixed/array-only compact promotion, BSON rebuild and released-reader rejection. |
| [test-parent-format-compatibility.py](../scripts/test-parent-format-compatibility.py) | Pinned actual v10 and v11 predecessors reject v11 and v12 fixtures without changing data or WAL. |
| [test-mvcc-compatibility.py](../scripts/test-mvcc-compatibility.py) | Pinned actual v12 predecessor rejects v13 retained-WAL fixtures without changing either file. |
| [test-v8-differential.py](../scripts/test-v8-differential.py) | Separate released/current processes compare generated mutations and complete logical/index results across plain/encrypted legacy and upgraded files. |

The parent-ref arguments are intentional compatibility boundaries. Updating a pin
requires checking that the selected binary still lacks the newer capability.

## Fault model and operational limits

The crash devices distinguish volatile bytes from durable bytes. Tests include
lost unsynced writes, prefix/sector tears, selected later writes persisting first,
failed reads/writes/syncs, process termination, corruption and repeated recovery.
The exact fault combinations differ by suite; finite tests and fuzz campaigns do
not establish safety for every possible schedule or hardware failure.

Successful durable sync must persist its addressed bytes. Power-safe overwrite
must preserve previously synced bytes outside the write range, including neighboring
bytes in a physical sector shared by WAL frames. CRCs detect accidental damage,
not adversarial rewriting. Independent damage to required data and recovery copies
can be unrecoverable. Ordinary commit fallback reports reduced durability.
Checkpoint, publication and preamble barriers attempt an actual sync; a failed
sync stops them. Storage that answers "cannot sync" (#2242) degrades them to
ordered OS-cache flushes that survive a process crash, not power loss, as before
#2818; encrypted preambles still require a successful sync. On Unix, released .NET
runtimes report every fsync failure as success (dotnet/runtime#124725), so file
handles are synced natively (`fsync`; `F_FULLFSYNC` with `fsync` fallback on macOS)
and the raw errno decides between "cannot sync" and a failed sync. "Read-only" (`EROFS`) is a failed
one: LiteDB syncs what it has just written, so the system switched the storage to read-only after an error and
drops what it had not written. For a commit that no sync covered yet, any I/O error but a refused operation (no space,
quota, size or file handle left, denied access, a file that others hold or that cannot be synced) counts the same way: storage that is gone answers with many
codes. Limit: NFS can answer a later write with "no space" for earlier ones that it dropped, so there a commit without a
sync (`DurableCommits=false`) can be reported as saved and be lost.

Caller streams require their own correct I/O behavior. In-memory fault models do
not validate a real filesystem, controller or device cache. Real-file and process
tests complement them; platform evidence must state the actual runtime and host.
Linux results alone do not establish Windows sharing-lock or NLS behavior, nor
does compiling a Framework target establish that tests ran on CLR 4. See the
[CI matrix](../.github/workflows/_reusable-ci.yml) and
[runtime validation rules](rules/validation.md#runtime-and-environment-coverage).

Long-lived readers can keep the WAL nonempty indefinitely. Retirement reuses
payload slots but retains witness metadata; it does not bound growth or recovery
cost and does not punch holes. Shared readers require one-host mutex/file-sharing
coordination and intact lease files. Exclude concurrent writers and checkpoints
throughout backup preparation and capture. Under that exclusive control, capture
data and WAL consistently, or close readers, complete a checkpoint and verify an
empty WAL before copying the data file. An empty-WAL check is not a lock against
later writes, and a successful partial checkpoint does not make the data file
alone a complete backup.

For final acceptance, run relevant focused suites and broader regressions on the
integrated head, replay the pinned fuzz corpus, and execute the affected predecessor
probes. Use [development commands](rules/development.md) with consistent
`TestingEnabled=true`; use the [fuzz runner's](../LiteDB.Fuzz/README.md) bounded
smoke/determinism tier before longer campaigns. Preserve exact failure images,
seeds and binaries. Unexplained failures or missing safety evidence remain blockers;
elapsed campaign time, test counts and this document are not substitutes for those
results.

## Legacy identification limits

A header tear cannot change the non-header page evidence used by the 5.x
classifier. It reads every non-header page prefix, requires valid legacy physical
IDs and bounds plus collection, index and data page kinds, and rejects the
classification on any modern page marker. The existing version-only-to-8 recovery
case and a complete legacy-shaped header over a modern body both recover.
The ambiguous class is a fully legacy-shaped header prefix (including the legacy
transaction sentinel and zero reserved modern metadata) over an entirely legacy
body. Header-only checksum cutover can leave every body page legacy. Restoring
the entire original header then recreates the exact released primary bytes; no
page inspection can distinguish that stale-write state from a foreign released
file beside the same journal. The explicit residual guard tests two real cutovers
(plain/encrypted), both access modes and repeated preserving refusal. These four
configurations are the measured residual set, not a bound on all possible files.

The v4/v7 discriminator requires the complete 27-byte ASCII signature at offset
25 and version 7 at offset 52. At offset 33 a modern signature has `*`, whereas
v7 needs `i`; clearing bits or replaying modern header bytes cannot produce that
value. For a uniformly randomized signature the exact-match probability is
2^-216 (before also requiring version 7); this is a random-corruption argument,
not protection against an adversary choosing bytes. Partial AES ciphertext tears
are tested separately by the 288/380 matrices, with no false legacy recognition.
A raw encryption preamble likewise requires its entire reserved region to be
zero outside the salt/password-check blocks; a marker-like byte alone is rejected.
