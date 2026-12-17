# Checkpoint sync modes

A checkpoint copies committed WAL pages into the data file and then empties the
WAL. The default protocol ([header publication](header-publication.md)) uses
four device syncs. `Checkpoint Syncs=4|2|1` (connection string) or
`EngineSettings.CheckpointSyncs` selects how many a full checkpoint issues:

| Mode | Syncs | Power loss / OS crash | Process crash | Default |
| --- | --- | --- | --- | --- |
| 4 | WAL, footer, data, header salt | safe | safe | yes |
| 2 | WAL+footer, data | safe (same states as 4) | safe | no |
| 1 | data only | **unsafe**: can corrupt the file | safe | no, explicit opt-in |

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
bytes 156..159 stay zero and footers carry no barrier flag.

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
2. Copy the pages. Then rewrite page 0 (the newest header image) with
   salt `R = succ(G)` and `Q` in header bytes 156..159.
3. Sync the data file.
4. Truncate the WAL (no sync). New frames use salt `R`, sequences restart at 1.

### Recovery rules (all modes)

- **Generation choice.** A header with `Q = 0` accepts frames with its salt
  only, as before. A header with `Q != 0` names a previous chain `P = pred(salt)`.
  Recovery reads the WAL from position 0 with salt `P`; if that verified chain
  reaches the confirmation with sequence `Q`, frames use `P` (the previous
  generation, replayed again; later commits appended to it are kept). Otherwise
  frames use the header salt. A previous chain that is incomplete is never
  replayed, even partially: its gap means a newer generation overwrote it after
  the data sync, and a prefix of an old generation would roll pages back.
- **Footer.** A flagged footer whose bound WAL CRC no longer matches, next to a
  checksum-valid primary header, is obsolete and removed (writable open). A
  mismatch means either the barrier never completed (no data page was touched),
  or a later generation overwrote the prefix after the data sync. With a torn
  primary the mismatch still fails the open, as an unflagged footer does.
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

A writable open that selects the previous chain keeps appending to it. Its next
checkpoint publishes `succ(G)` again with the new `Q`; stale `R` frames were
removed and synced when the open discarded the tail after `G`.

### Guarantees and limits

Mode 2 tolerates the same modeled power-loss states as mode 4: lost, torn and
reordered unsynced writes, with successful syncs honored. Two things differ:

- **Media damage after the WAL sync.** Mode 4 refuses an open when WAL redo was
  damaged after the copy started (the footer's bound CRC). In mode 2 a damaged
  prefix looks like an unfinished barrier or a later generation, so a WAL damaged
  after a successful sync is recovered to its verified prefix and is not
  reported as damaged redo. This is the `corrupt-input` model, not power loss.
- **Older v6 builds.** Headers with `Q != 0` are unknown to engines built before
  this change. Steady-state mode-2 files open normally there (the header salt is
  the one in use). A file whose mode-2 copy was interrupted by a crash and that
  is then opened by such an older engine can lose the redo of that checkpoint.
  Recover with this engine first. 5.0.21 cannot open v10+ files in any mode, so
  its compatibility is unchanged.

Mode 2 applies to full checkpoints that empty the WAL. These keep the mode-4
protocol: partial checkpoints under live readers, a WAL with a retirement root,
the legacy drain before v10 conversion, the WAL reset by index migration, and a
generation whose last sequence exceeds `uint.MaxValue`.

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
| After the data sync | Same as mode 2 |

Mode 1 matches the checkpoint ordering of LiteDB 5.0.21. Use it only where the
file can be restored or rebuilt. It is never chosen implicitly.

## Interplay

- **Storage that refuses sync** (`durableLogFlush=false`): the mode-2 barrier
  degrades like the mode-4 barriers, to ordered writes without a device sync.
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

- `CheckpointModes_Tests`: each step of mode 2 and 1 interrupted by modeled power
  loss (torn header, torn data page, lost or torn footer, prefix not durable),
  stale `G` replay, `R` overwriting `G` partially, mode switches 2→4, 4→2, 1→4
  across a crash, read-only recovery, encryption.
- The existing crash, power-loss and fault suites run with
  `LITEDB_TEST_CHECKPOINT_SYNCS=2` in a CI partition.
- Fuzz targets `wal` and `power-loss` take the mode from their input.
