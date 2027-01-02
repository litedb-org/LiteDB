# Checkpoint sync modes

A checkpoint copies committed WAL pages into the data file and then empties the
WAL. The default protocol ([header publication](header-publication.md)) uses
four device syncs. `Checkpoint Syncs=4|2|1` (connection string) or
`EngineSettings.CheckpointSyncs` selects how many a full checkpoint issues:

| Mode | Syncs | Power loss / OS crash | Process crash | Media damage to synced WAL | Default |
| --- | --- | --- | --- | --- | --- |
| 4 | WAL, footer, data, header salt | safe | safe | open refused | yes |
| 2 | WAL+footer, data | safe (same states as 4) | safe | **weaker**: see below | no, experimental opt-in |
| 1 | data only | **unsafe**: can corrupt the file | safe | not covered | no, experimental opt-in |

**Modes 2 and 1 are experimental** (decision D-03 in [v6 decisions](v6-decisions.md)).
Choosing either also needs `Checkpoint Syncs Experimental=true` in the connection
string (`ConnectionString.CheckpointSyncsExperimental` or
`EngineSettings.CheckpointSyncsExperimental`). Without it, parsing the connection
string, or opening an engine whose settings choose mode 2 or 1, throws an
`ArgumentException` that names the opt-in key. Mode 4, the default, needs no
opt-in; the opt-in itself changes nothing in mode 4. The modes stay experimental
at least until a device-level power-cut campaign (D-09) and one release of field
use: mode 2 is weaker than 4 against media damage (below), and older pre-release
v6 builds mishandle an interrupted mode-2 copy ("Older pre-release v6 builds" below).

Choosing mode 2 accepts one trade-off. Against power loss it is as safe as mode
4. Against media damage to WAL bytes that were already synced, it is weaker when
the damage sits next to a page 0 that is still the pre-checkpoint header or is
already the checkpoint's final header. Mode 4 then refuses the open. Mode 2 opens,
keeps the verified WAL prefix, and reports the discarded tail in
`$database.recoveryInvalidWalTail` and `recoveryDiscardedWalBytes`. Data the
checkpoint had partially copied is not repaired from the lost redo. Without
another write, mode 2 cannot tell such damage from a newer WAL generation.

The mode is a per-connection setting, like `DurableCommits`, and independent of
it: `DurableCommits` decides whether a commit syncs the WAL; the mode decides how
a checkpoint orders and syncs the WAL, data and header. Recovery does not depend
on the mode. Any engine opens and recovers a WAL, footer or header written in any
mode, so switching modes between opens needs no conversion.

`$database.checkpointSyncs` reports the mode and
`$database.checkpointPowerLossSafe` is `false` in mode 1, next to
`durableLogFlush`.

## Mode 4 (default)

Unchanged; see [header publication](header-publication.md). Its bytes, syncs and
recovery decisions are identical to the protocol before this feature. Header
bytes 129 and 156..159 stay zero and footers carry no barrier flag. A mode-4
salt rotation clears both after a mode-2 checkpoint set them.

0. Verify the whole WAL.
1. Pad the WAL to a frame boundary and sync it.
2. Append the 16 KiB footer (current header copy, descriptor binding the CRC of
   the WAL prefix) and sync it.
3. Copy the pages, sync the data file.
4. Write a new random generation salt into the header and sync it.
5. Truncate the WAL (no sync).

## Mode 2

SQLite's WAL mode with `synchronous=NORMAL` needs two barriers because
replaying an already checkpointed WAL is harmless and a new WAL generation is
recognized by its salt. LiteDB keeps the salt in the data header, so the
protocol records the next salt and the extent of the WAL being checkpointed in
the header written during the copy.

Let `G` be the salt of the WAL being checkpointed and `Q` the commit sequence of
its last confirmation. `succ(s)` increments the first eight salt bytes as a
little-endian counter; `pred` reverses it.

0. Verify the whole WAL (unchanged).
1. Pad the WAL, append the footer with the *single-barrier* flag (descriptor
   offset 156, `CKS2`), and sync once. The first checkpoint of an engine also
   syncs the WAL directory entry, as in mode 4.
2. Write page 0 with the *copy flag* (header byte 129 = `C2`), then copy the
   pages (a copied header image keeps the flag), then rewrite page 0 without
   the flag, with salt `R = succ(G)` and `Q` in header bytes 156..159.
3. Sync the data file.
4. Truncate the WAL (no sync). New frames use salt `R`, sequences restart at 1.

The writes in step 2 have no order on the device; the flag only tells recovery
that a copy had started once page 0 changed (see the footer rule).

### Recovery rules (all modes)

- **Generation choice.** A header with `Q = 0` accepts frames with its salt
  only, as before. A header with `Q != 0` names a previous chain `P = pred(salt)`.
  Recovery reads the WAL from position 0 with salt `P`; if that verified chain
  reaches the confirmation with sequence `Q`, frames use `P` (the previous
  generation, replayed again; later commits appended to it are kept). Otherwise
  frames use the header salt. A previous chain that is incomplete is never
  replayed, even partially: its gap means a newer generation overwrote it after
  the data sync, and a prefix of an old generation would roll pages back.
- **Footer.** A flagged footer whose bound WAL CRC no longer matches is obsolete
  only next to a checksum-valid primary that is byte-identical to the footer's
  header copy (the barrier never completed, so no page was written) or that is
  the copy's final header (no copy flag, a redo sequence, and the successor of
  the footer header's salt: a later generation overwrote the prefix after the
  data sync). Any other primary, torn or valid, means the copy had started: the
  open fails without changing either file, as with an unflagged footer.
- **Previous chain.** A writable open that replays a previous chain keeps
  appending to it; that chain's next checkpoint uses the four-sync protocol, so
  a mode-2 final header always carries the successor of its footer's salt.
- **Durable copy flag.** Recovery does not rewrite a valid page 0, so an
  interrupted copy can leave its flag durable. A checkpoint whose durable page 0
  carries the flag uses the four-sync protocol, which clears it. Otherwise the
  flagged page would become the footer's header copy, identical to the copy's
  first page-0 write, and damaged redo next to that started copy would pass as an
  incomplete barrier. Clearing the flag in the footer copy instead would turn a
  power-loss state (flagged primary, torn barrier) into a false refusal.
- **Redo still needed.** A footer's bound WAL must verify while the selected
  header still accepts a salt the footer's header accepted. With `Q = 0` on both
  this is the existing "same salt" test.
- A retirement root and `Q != 0` never coexist; such a header fails closed.
  Publishing a retirement root rewrites the header salt to the generation in
  use and clears `Q`.

### Crash windows (mode 2)

`H0` is the durable header before the checkpoint, `H1` the copy-window header.
"Previous chain" is `G`, verified complete through `Q`.

| Crash | Durable state | Next open |
| --- | --- | --- |
| Before step 1 sync returns | Data untouched. WAL prefix and footer may each be partial | Footer missing or torn: ignored as a torn tail. Footer intact, prefix incomplete: flagged and primary valid, so obsolete. WAL recovered to its verified prefix, like mode 4 |
| During step 2 (copy) | WAL and footer durable; data pages partial or torn; page 0 is `H0`, `H1` or torn | `H0`: accepts `G`, redo. `H1`: previous chain complete, redo. Torn: footer header (`H0`) bootstraps, redo. Bound WAL verified when it is still needed |
| After step 3, before new frames are durable | Data complete, page 0 = `H1`; WAL = `G` (+footer) or empty | `G` complete: replayed again (same page images, no change). Empty: new generation `R` |
| After frames of `R` are durable | `H1`; WAL starts with `R` frames, stale `G` frames or footer may follow | `G` chain broken at position 0: `R` selected; stale tail discarded and synced; stale flagged footer obsolete |
| `R` frames partly durable (unsynced commit) | Some `R` frames over `G` | `G` incomplete: not replayed. `R` chain from position 0 or nothing: only unacknowledged commits are lost |
| Repeated crash during recovery | Recovery writes nothing before its own syncs | Same decisions again |

A writable open that selects the previous chain keeps appending to it and
checkpoints it with four syncs. Stale `R` frames were removed and synced when
the open discarded the tail after `G`.

### Guarantees and limits

Mode 2 tolerates the same modeled power-loss states as mode 4: lost, torn and
reordered unsynced writes, with successful syncs honored. Two things differ:

- **Media damage after the WAL sync.** Mode 4 refuses an open when WAL redo was
  damaged after the copy started (the footer's bound CRC). Mode 2 refuses too
  while page 0 shows the copy (flagged, or torn). If page 0 is still the old
  header (its write was lost while other pages landed) or already the final
  header, damage looks like an unfinished barrier or a newer generation: the WAL
  is recovered to its verified prefix and `$database.recoveryInvalidWalTail`
  reports the discarded tail. Beside the final header, the open is refused instead
  when more pages of the WAL are missing in the data file than frames are damaged or
  blank, or when one of them is from a commit after sequence `Q`
  ([logs of another generation](page-and-wal-checksums.md#logs-of-another-generation)). This is the `corrupt-input` model combined with
  lost writes, not power loss alone.
- **Older pre-release v6 builds.** Headers with `Q != 0` are unknown to engines
  built before this change. Steady-state mode-2 files open normally there (the
  header salt is the one in use). If a mode-2 copy was interrupted by a crash, an
  older build reads the new salt, ignores the footer, discards the previous WAL
  chain as an invalid tail and syncs that. This can leave the file inconsistent
  (old and new pages mixed, which page checksums do not detect) and deletes the
  redo that could repair it. The same applies to commits appended after a Shared
  checkpoint whose WAL reset was refused (busy lease): an older build drops those
  acknowledged commits too. Recover with this engine first. Only pre-release v6
  builds are affected; 5.0.21 cannot open v10+ files in any mode, so its
  compatibility is unchanged.

Mode 2 applies to full checkpoints that empty the WAL. These keep the mode-4
protocol: partial checkpoints under live readers, a WAL with a retirement root,
a replayed previous chain, an outstanding header journal, the legacy drain
before v10 conversion, the WAL reset by index migration, and a generation whose
last sequence exceeds `uint.MaxValue`. In Shared mode a full checkpoint whose
reset lease is busy keeps the WAL after publishing `R` and `Q`; recovery and the
next checkpoint treat that WAL as a replayed previous chain.

## Mode 1

As mode 2, but step 1 only flushes the footer to the operating system. No WAL
device sync and no directory sync precede the copy; the data sync remains.

The operating system keeps every write of a crashed process, so a process crash
recovers exactly as mode 2. A power loss or OS crash during or soon after the
checkpoint can persist copied data pages while the WAL frames, footer or
padding they depend on never reach the device:

| Crash (power loss) | Possible result |
| --- | --- |
| During copy, torn header, footer not durable | Open fails: the header cannot be recovered |
| During copy, `DurableCommits=false` | Copied pages of commits whose frames were never synced: a partially applied transaction, undetected |
| During copy, durable commits | WAL frames were synced by their commits; torn data pages are redone |
| After the data sync | As mode 2, except that the WAL was never synced. If only parts of it reached the device and the data file is complete, the next open can refuse the pair as [logs of another generation](page-and-wal-checksums.md#logs-of-another-generation): more pages can then differ than one torn commit explains |

Mode 1 matches the checkpoint ordering of LiteDB 5.0.21. Use it only where the
file can be restored or rebuilt. It is never chosen implicitly.

## Interplay

- **Storage that refuses sync** (`durableLogFlush=false`): the mode-2 barrier
  degrades to ordered writes without a device sync, as the mode-4 barriers do.
  Neither mode is power-loss safe on such storage, but mode 2 accepts more
  states silently. Without a real barrier, a durable footer can sit next to an
  unsynced prefix while the final header and part of the data land. The
  flagged-footer rule then keeps the verified prefix and certifies a partial
  copy, where mode 4 (same salt, bound CRC) refuses the open.
- **Group commit, `DurableCommits`**: unchanged. Mode 2 syncs the WAL before
  copying even when commits did not.
- **Encryption and caller streams**: the footer, frames and header pass through
  the same streams as in mode 4; the header bytes and descriptor flag are
  plaintext fields inside encrypted pages.
- **Shared mode.** Each checkpoint is self-contained under exclusive ownership,
  and peers learn the new salt when they reopen, as after a mode-4 salt rotation:
  with an empty WAL a header with `Q != 0` selects its own salt. Participants
  using modes 4 and 2 can share a file. Mode 1 is refused in Shared mode: one
  participant's opt-in would remove the power-loss guarantee for every other
  participant, and no cross-process agreement channel exists. The setting is part
  of the linger fingerprint, so a parked connection is not adopted by a
  connection with another mode. WAL truncation next to peers, linger and writer
  tenure are unchanged: they use the same reset lease and structural fence.

## Validation

- `CheckpointModesPowerLoss_Tests` records every write, truncation and sync of
  both files and recovers every distinct image for power failing after each
  event: pending writes lost, all kept, only the last kept, the first lost, the
  last torn at 512 or 64 bytes, and each single data write alone before the data
  sync. The oracle is the committed documents, user version and index results;
  read-only recovery must leave both files byte-identical, and each image is
  then reopened writable twice (append, checkpoint) and read again. Mode 4 runs
  the same images as the control. Further cases: mode switches 2→4, 4→2, 1→4,
  1→2 across a crash; mode 1 at every process-crash boundary, and a positive
  control that mode 1 fails some power-loss image; next-generation frames over a
  stale previous chain whose first frame is a complete header-only commit (the
  test asserts it reaches that state) never roll the header back; damaged redo
  after the copy started fails closed in modes 4 and 2.
- `CheckpointModes_Tests`: syncs per checkpoint (4: WAL 2, data 2; 2: 1, 1;
  1: 0, 1) with durable and non-durable commits, plain and encrypted; header
  bytes; settings, connection string, `$database`; Shared refusal of mode 1;
  Direct host mismatch; file-backed reopen.
- CI job `checkpoint-modes` runs the crash, power-loss and fault suites (about
  2,500 tests selected by class name, in sessions under the 300 s limit) with
  `LITEDB_TEST_CHECKPOINT_SYNCS=2` and the experimental opt-in
  `LITEDB_TEST_CHECKPOINT_SYNCS_EXPERIMENTAL=true`. Only `TESTING` builds honor
  them, only for the value 2, and only for engines that choose no mode; mode 1 is
  never enabled implicitly, and without the opt-in variable the forced mode is
  refused like an explicit one. The job fails closed: its first session runs
  `CheckpointSyncsEnvironment_Tests`, which asserts that the opt-in is set and
  that such an engine reports `checkpointSyncs == 2`, and `check_trx_executed.py` fails any session whose TRX
  did not complete, executed no test, or did not pass every test. Tests of the
  four-sync barriers pin `CheckpointSyncs=4` and have mode-2 counterparts.
- `DamagedRedoAfterACopyStartedFromAFlaggedHeader_FailsClosed` starts from a
  recovered, durably flagged page 0 and opens every started-copy image with
  damaged redo; without the four-sync rule for flagged headers it opens one.
- Not imaged yet: power loss during recovery's own writes (footer removal, tail
  discard, the four-sync checkpoint of a replayed chain) and the Shared
  busy-lease state with commits after `Q`; both are argued above. The open-time
  previous-chain probe reads one frame in steady state and is not benchmarked.
- Fuzz: `wal` cycles modes 4, 2, 1 per scenario and recovers in the next mode;
  `power-loss` alternates 4 and 2 per matrix pass and recovers in the other.
- Benchmarks: the Phase 1 benchmark gate takes `checkpoint_syncs` in comparison
  mode only. Each v6 result records its mode; the evaluator derives report-only
  (no verdicts) from that metadata. The candidate's configs, durable writers
  included, apply the mode and verify it in `$database` outside timed loops.
