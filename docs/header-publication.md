# Recoverable header publication

Format v10 uses the existing WAL to protect header replacement. This works with
files, caller-owned streams, and encryption; it does not require a sidecar file
or an atomic 8192-byte header write. A validated recovery copy is read before the
ordinary data-header checksum gate. Without such a copy, header corruption still
fails explicitly rather than being certified with a new checksum or salvaged
automatically.

## Checkpoint

Before changing either file, a checksummed checkpoint runs the same complete-WAL
transaction verifier as startup recovery and requires its confirmed transaction
IDs to match the live committed set. This catches a missing confirmation or stale
safepoint frames even when individual CRCs still verify. Failure stops the engine
and leaves both files unchanged for subsequent recovery. The exclusive lock
prevents engine writers from changing the WAL between validation and copying.
The extra pass keeps transaction summaries rather than buffering entire page
payloads; copying still verifies each frame's checksum.

1. Append the current, checksum-validated data header and a descriptor to the WAL.
   This temporary footer is 16384 bytes, encrypted through the same stream as the
   WAL. The descriptor also binds a CRC of the complete preceding WAL. Sync it
   together with the preceding WAL before writing any data pages.
2. Copy committed WAL pages to data and sync data.
3. Publish and sync the new generation salt in the data header.
4. Truncate the WAL. A surviving old WAL cannot match the new salt. The next open
   checks that its commits are in the data file and then removes it together with its
   footer ([logs of another generation](page-and-wal-checksums.md#logs-of-another-generation)).

If a crash tears the header in steps 2 or 3, opening validates the footer and uses
its intact header to bootstrap ordinary WAL recovery. A writable open writes and
syncs that header before removing the footer; the redo frames remain available.
If the primary v10 header is already valid, it takes precedence over the recovery
copy, including when its newer salt proves checkpoint completed. A read-only open
uses the recovered header in memory and preserves both files exactly.

Before repairing a header or removing a journal, recovery verifies the bound WAL
CRC whenever the selected header still has the journal's generation salt. Damage
to that redo after data copying begins fails the open without changing either
source; discarding a damaged transaction at that point could leave its copied
pages in the database. A valid newer salt proves data publication completed, so
obsolete redo need not remain intact. Rebuild uses the same check and reports
failure rather than presenting partially checkpointed data as a healthy rebuild.

The footer is excluded from logical WAL lengths and transaction verification.
Computing the bound CRC validates those exact frames and transactions again and
matches the live confirmation end/sequence. This prevents damage appearing after
preflight from being sealed as authoritative redo by a separate unchecked read.
Appending transaction pages while a footer is active is forbidden. A failed
checkpoint closes the engine; a failed repair preserves the recovery record for
another open. Semantic-error marker writes also retain a header recovery copy.
Rebuild's reader uses the same journal selection and WAL verification rules.

`Checkpoint Syncs=2|1` replaces steps 1–4 with one WAL barrier (none in mode 1)
and one data barrier; see [checkpoint modes](checkpoint-modes.md).

## Automatic v8/v9 conversion

After recovering/checkpointing the legacy WAL and syncing both files, cutover
only overwrites page zero. Other allocated pages keep their legacy representation
until ordinary writes checkpoint them. The temporary legacy header redo and
journal occupy **32 KiB**, excluding the encryption preamble, independent of the
data-file size. Documents and indexes are not rebuilt, and no permanent backup
file is created. Draining a nonempty legacy WAL still costs its normal checkpoint.

The conversion protocol is:

1. Start an unconfirmed legacy-shaped intent page. Write and sync its first
   32 bytes before extending it; a torn initial write is shorter than a legacy
   page. Write and sync the remainder, containing the original header and an
   independent CRC. No database page has changed yet.
2. Write and sync one unconfirmed legacy header redo page.
3. Append and sync a prepared header copy, independently checksummed and binding
   a CRC of the entire redo prefix.
4. Append and sync the footer descriptor, which is also a legacy header
   confirmation. Its checksum covers both footer pages. Confirmation cannot
   precede the durable redo and prepared copy.
5. Publish and sync the v10 header with its generation salt, `Mixed` coverage,
   and `LegacyLastPageID` from the checkpointed legacy header (`Complete` for an
   empty database). Only then truncate and sync the temporary WAL. Subsequent
   transactions use exclusively v10 WAL frames.

There is no in-place data-page rewrite during cutover, including with encryption.
Subsequent checkpoints use the normal verified v10 WAL and header journal when
converting touched pages; torn data/marker writes replay from that WAL.

An intact intent without a verified preparation means the backup was incomplete:
current readers ignore it and use the unchanged legacy data. This matters for
encrypted tears, whose random plaintext can resemble a confirmation bit or page
ID. The intent is accepted only while the primary legacy header still matches
its original contents, ignoring reserved journal metadata and the unused
transaction field.

A released engine still reads that unchanged legacy primary and may append and
acknowledge commits after the unsealed records before crashing without a
checkpoint. All conversion records are unconfirmed transaction 1, so such a WAL
is ordinary legacy redo. Recovery locates the first slot after the intact intent,
redo and prepared records. A page there that no torn conversion write can
produce (its first AES block differs from the record's, and it is a well-formed
legacy page with a later transaction and a reachable page ID) marks a legacy
tail: read-only and writable opens recover the whole WAL by legacy rules, and a
writable open converts again after its legacy checkpoint. That block holds only
the low 16 bits of the transaction ID, so a header-only commit whose ID is
congruent to 1 modulo 2^16 shares it. Such a page is still recognized by its
second block: it is confirmed and repeats the record's remaining header fields,
which neither a plain tear (record or zero bytes) nor an encrypted tear (a
garbage block) produces. Released engines number their commits after the records'
transaction 1. A confirmed transaction 1 therefore occurs only as the
conversion's own confirmation page. In the slot after a prepared record it is
treated as that torn confirmation. Anywhere else it fails with
`PageChecksumException` without changing either file. One torn write is the
most an interrupted conversion leaves, so any longer tail that is not recognized
fails with `PageChecksumException` without changing either file; checkpointing
it with the released engine first lets the current engine convert. A released
engine cannot append after v10 publication, so a legacy tail with a published
primary is also rejected.

A valid preparation proves the complete redo prefix even if the final
confirmation tears. Current readers validate that prefix and expose a logical
confirmation on its last header page, hiding the physical footer. Writable open
checkpoints this verified redo before retrying conversion; read-only open uses it
without modifying the images. Once the primary v10 header is valid, the old
conversion redo is ignored and can be removed after syncing that header.

These records retain legacy page layouts until v10 publication. The compatibility
test checks that LiteDB 5.0.21 can read, write, and checkpoint an interrupted
conversion before publication, and that the current engine then preserves those
writes on conversion, with or without an intervening legacy checkpoint. The same
holds when conversion stopped at the redo or footer slot before sealing. If older
engines append commits after the completed footer, current recovery locates that
footer from the intent and replays the subsequent legacy transactions too.

The checkpoint that drains a legacy WAL before conversion appends a header journal to that
WAL too: an unconfirmed copy of the header and the footer descriptor. When it is interrupted
and an older engine then appends commits, the pair is no longer at the end. Legacy replay
passes over the descriptor, known by its magic, its position and its missing confirmation;
its checksum does not count, because the page holds no redo even when it is torn. Any other
page that is not a legacy page still fails the open. The
[index compatibility script](../scripts/test-index-compatibility.py) runs the sequence with
LiteDB 5.0.21 and killed processes.

Older engines still use their own legacy recovery rules;
use the current engine to recover torn conversion records. After publication,
the v10 format boundary prevents old engines from reading checksummed WAL frames.

## Encoding and durability limits

Footer descriptor offsets, relative to its second 8192-byte page, are:

| Offset | Size | Field |
| --- | --- | --- |
| 132 | 8 | `LDBJRNL1` magic, little-endian |
| 140 | 8 | Byte position of the footer in the decrypted WAL |
| 148 | 4 | CRC32C of both pages, with this field zeroed |
| 152 | 4 | CRC32C of the entire WAL prefix preceding the footer |

Conversion's prepared copy uses `LDBPREP1` at offset 132 and a page-local CRC at
148, plus the redo position and CRC at the same offsets. The intent uses
`LDBEGIN2`, position zero, and its own page-local CRC. Its completed footer
starts at 16384 bytes, after intent and header redo. The reader also recognizes
the earlier draft `LDBEGIN1` intent and its page-count-derived footer position. These offsets are reserved
header bytes, outside pragmas and the collection map. All checksums cover
plaintext; the stream encrypts complete AES blocks afterward.

Automatic conversion and checkpoint sync the WAL before editing data. A sync that
fails (an I/O error, disk full) closes the engine before data is overwritten,
preserving data and recovery frames. Semantic-error marker writes require the
same durable journal before changing the header; a failed sync leaves that header
intact during shutdown.

Log storage that rejects sync as unsupported (some network shares and virtual
file systems, #2242) is different: it can never make recovery information durable.
Conversion, checkpoint and marker writes then proceed in the same write order
without the device sync, as before #2818, reported by
`$database.durableLogFlush=false`. The ordered writes reach the operating system,
so a killed process still recovers; power loss can lose recent commits or leave a
checkpoint partially applied, the same risk as before #2818. Every barrier still
attempts a real sync first, so storage that syncs again regains the full
guarantee. Data-file syncs are never downgraded.

A legacy header found beside checksummed WAL frames (the conversion's header never reached
the device while its log did, or a data file restored without its log) fails the open without
changing either file, since legacy rules would replay the frames as pages at positions read
from their trailers.

Successful syncs must actually persist the bytes. Independent damage to both the
primary data and its durable recovery copies can still require restore or salvage.

Writes also require power-safe overwrite: bytes outside the addressed write range
that were previously synced must remain intact. The 8256-byte WAL frames can share
512/4096-byte physical sectors. Sector-boundary tests lose new bytes in a shared
sector while preserving the acknowledged prefix and allowing later confirmation
sectors to persist. Storage that tears previously synced neighboring bytes outside
the write range violates this assumption and can lose acknowledged commits; the
checksums do not replace device power-loss protection.

### Repeated crashes while only an intent exists

An unsealed conversion intent is evidence that the primary legacy header has not
yet been replaced. Recovery checks that primary against the intent, excluding only
transaction/journal metadata, and keeps the exact primary bytes. It must not copy
intent metadata into page zero: a second crash could tear that unnecessary write
inside an AES block, while no sealed redo exists to repair the result. The next
conversion writes the header only after publishing complete recovery records.
`ConversionIntentRecovery_Tests` exercises v8/v9, plain/encrypted files and torn
writes during that subsequent publication. Fuzz seeds 4058733 and 3163459 pin the
repeated-recovery workloads that exposed the premature write.

WAL directory entries are synced on Unix before journal-protected data overwrites.
Writable repair also syncs the selected journal before replacing a damaged header;
a failed journal sync leaves the primary and recovery bytes untouched.

### Interrupted encrypted WAL creation

An encrypted WAL may be interrupted before its hidden 8192-byte preamble exists.
Writable completion occurs only after the main data stream has authenticated the
password. A short preamble must contain the encryption marker, only zero reserved
bytes, and an intact prefix of the password-check ciphertext expected for its salt
and password. Completion retains all existing salt and check-prefix bytes and
fills only the missing suffix. Foreign markers, non-prefix ciphertext, or other
content fail without changing either source. Generic data-file preamble rules
remain unchanged, and WAL files at or above the hidden-page boundary use ordinary
encrypted-stream validation; this is not a repair for missing WAL payloads.

New WAL creation syncs the salt before writing the check block and syncs the check
before extending the hidden page. These barriers also apply to resumed creation,
so another interruption cannot leave later preamble bytes without their durable
prerequisites. Read-only opens and rebuild inspection validate a short preamble
and expose an empty logical WAL without changing its physical bytes.
Failure of any preamble sync aborts initialization or closes the committing engine;
it never uses the ordinary commit-sync fallback. Tests inject both I/O failures and
unsupported-sync errors at all three barriers and verify recovery of cached and
durable images, as well as repeated tears of the initial and resumed writes.

## Transaction allocation reservations

`LastPageID` and the live empty-page head also serve the in-process allocator.
An allocation reserves its ID under the header monitor and records the owning
`TransactionPages`. Other writers cannot reuse it. Those volatile fields alone
are not a durable allocation image: another transaction can commit first, or the
owner can disappear without rollback.

Every transaction that publishes a header therefore emits ordinary empty-page
images for the other owners' reservations and links them ahead of the live free
list **in its confirming header clone only**. The empty images and header belong
to the same WAL transaction and use its existing complete-transaction checksum
proof and durable barrier. A header cannot publish an unwritten hole, an absent
extension, or an unlisted reserved free page. No uncommitted document, index,
schema or collection root is published. The live allocator still excludes those
IDs. The owner's eventual commit replaces its own empty images and excludes its
reservations from the persisted free chain; rollback returns its pages while
preserving all other owners' empty recovery images. Reservation ownership ends
only after WAL-index confirmation.

After process death, ordinary WAL recovery ignores unconfirmed private images
and sees the reserved IDs as free pages. Checkpoint copies only confirmed page
versions. No open-time scan, clamping, new repair transition, forced close-time
rollback or format change is involved. Existing v6 readers understand all these
pages, and v5 upgrade/cutover paths are unchanged. This prevents new inconsistent
allocation images; it does not repair files already damaged by the earlier bug.

The uncontended writer emits the same number of pages and flushes as before.
While other allocating transactions remain open, their empty images are emitted
once and again only when their free-list links change. A cache of confirmed links
avoids rewriting an idle writer's entire reservation set on every header commit.
Building the recovery chain still visits active reservations; work is bounded by
active reservation size, not database size. Interleaved allocating writers can
require extra WAL images, with no additional flush or open-time scan.
The allocation regression suites cover extension holes/tails, reused free pages,
owner commit/rollback, multiple owners, safepoints, partial checkpoint, process
kill, physical torn/lost writes, repeated recovery and allocation reuse. The raw
byte/free-list oracle and the root-to-node/block reachability oracle are
independent of the publication implementation.
