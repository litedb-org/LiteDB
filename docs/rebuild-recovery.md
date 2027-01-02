# Rebuild installation and incomplete recovery

Rebuild prepares and checkpoints a complete replacement before installing it.
The original data and WAL are moved to backup paths. If installation fails,
LiteDB tries to restore the original pair or publish the completed replacement.
It never restores the original WAL beside replacement data. When a replacement
remains live, the shared connection retains its requested password and collation.

Before the first rename, LiteDB creates and flushes a recovery marker next to the
database (`data-rebuild.db` for `data.db`). Its text records the live, backup and
replacement paths, including any numbered suffixes. It contains no passwords.
Only a confirmed complete original pair or replacement allows marker removal.

A marker that cannot be written or flushed guards nothing yet: the rebuild fails, no file has
moved, and the marker is deleted again. If that fails too, it blocks access like any other.

If recovery itself fails, the marker remains. Direct and shared file-backed opens
throw `LiteException.REBUILD_INCOMPLETE` (139), including read-only opens and opens
requesting upgrade or automatic rebuild. Checking happens before opening or
creating database files: a missing canonical file cannot become an empty database,
and original data missing its required WAL cannot silently serve stale rows.
An empty or partially written marker, which a crash can leave, also blocks access. Marker access errors
propagate rather than being treated as evidence that recovery completed.

A rebuild that is running normally has a marker too, for as long as it installs the
replacement. An open that meets one first waits for the path fence, which every rebuild
holds while its marker exists, and looks again: when the rebuild finished meanwhile the
open goes on. A marker that is still there inside the fence was left behind, and only that
one is reported as an incomplete rebuild. When the rebuild takes longer than the 5 s an
open waits for the fence, the open fails with an `IOException` ("Database admission is
busy; retry opening"). A platform without the fence (see [storage support](storage-support.md))
cannot tell the two apart and reports the marker as before.

Rollback is deliberately bounded. It settles on the original pair, else on the
completed replacement, else it stops and keeps the marker: every further
compensation step would itself be fallible. One failed rollback move still
leaves a complete, accessible database; only two or more can end guarded.
A replacement that will not be published is deleted, together with its WAL: when
building it fails, when the marker cannot be created, and when the original pair
is restored. It is a full copy of the database that may lack the original's
encryption. If it cannot be deleted, that is reported with the other recovery
errors, but it does not guard the database: blocking an intact original would
not remove the file.

The original rebuild exception is preserved. Its `Data["LiteDB.Rebuild.LiveState"]`
reports `original-restored`, `replacement-published` or `incomplete`. Additional
recovery errors are in its `Data["LiteDB.Rebuild.RollbackErrors"]` aggregate. A failure to remove the marker
also leaves access blocked, even if a complete database is already live. Removal
waits up to five seconds for a sharing violation to clear, because virus scanners
and sync clients briefly open a newly written file on Windows. Every rename of the
installation waits as long. The renames that undo a failed installation share a limit of 30
seconds, because access stays blocked when they fail too. The deletion of the replacement and of
the marker then gets at least five seconds for each file. The undo and the marker
also wait up to two seconds while access is denied, which Windows reports for a name whose
deletion waits for another program's handle.

While a Direct rebuild runs, which can take that much longer now, other calls on the same connection are refused
with error 137 ("already disposed"), and a `Dispose` waits for it. That error does not mean that the connection
is closed for good: retry after the rebuild returned.

On Unix every rename, the marker and its removal are followed by a sync of the directory, in every
connection mode ([#3011](https://github.com/litedb-org/LiteDB/issues/3011)). So a power loss at any moment leaves
the complete old database, a guarded one, or the complete new one, and when `Rebuild` returns the new files stay.
A failed sync fails the rebuild like a failed rename. When the syncs go on failing, the rollback still puts the
original pair back and reports `original-restored`, but it keeps the marker: without a sync nothing proves that a
power loss cannot undo the renames. In Direct and two-file Shared mode the database then stays guarded until you
[recover it](#recovering-a-guarded-database). In one-file Shared mode, dispose the connection: the next writable
one-file open restores the original pair, also when the failed rebuild had reported `replacement-published`; the old
password and collation apply then. A sync waits up to 5 s for a free file descriptor before it counts as failed.
If only the last sync fails, after the marker is gone, `Rebuild` throws as well, but the replacement is live
(`replacement-published`) and the requested password and collation apply. A power loss can then still bring the
marker back. In one-file Shared mode the marker says that the rebuild has finished, so the next open only removes it
and keeps the replacement with everything committed since. In the other modes the database is then guarded, although
the file at the live name is complete. Check the disk after such an error.

On storage that cannot sync a directory at all, which the first sync shows, Direct and two-file Shared still rebuild, without this guarantee.
One-file Shared, the default Shared mode, refuses the rebuild there and changes nothing: use a Direct connection for
it. Windows has no such sync: there NTFS decides when a rename is on the disk, so a power loss right after `Rebuild`
can still bring back the old files.

## Files that stay readable

A rebuild that sets, changes or removes a password does not touch other copies of the data:

- **Backup files.** `data-backup.db` and `data-log-backup.db` (with a number after more rebuilds) are the original
  files. After a first password they hold the whole database **unencrypted**; after a change they still open with the
  old password. LiteDB never deletes them. Verify the rebuilt database, then delete them yourself.
  If the closed engine leaves commits in a caller's `LogStream`, which is normal in Shared mode and happens in Direct
  mode with `CHECKPOINT` 0, the rebuild copies them to `data-log-backup.db`. That copy has the old password, or none.
- **Files of a killed rebuild or upgrade.** While one runs, `data-temp.db` and `data-temp-log.db` hold the new
  database. If it removes a password, they are readable. When the process dies before the recovery marker exists, they
  stay, and LiteDB neither removes nor reports them: it cannot know whether a file with this name is its own, or
  whether somebody has used the copy since. The next attempt takes another name (`data-temp-1.db` and so on), so a
  service that is killed during every upgrade leaves one more copy each time. A copy of a caller's `LogStream` (`data-log-backup.db` without a
  `data-backup.db` of the same time) can stay as well. Delete them when no process has the
  database open and there is no recovery marker (`data-rebuild.db`). A marker names its replacement; a one-file
  Shared open that recovers the database deletes that one.

Deleting a file does not erase its blocks from the disk.

## A caller's log stream

A database with a `Filename` and a `LogStream` is not rebuilt while a file is at the usual log name (`data-log.db`):
`Rebuild` throws `InvalidOperationException` and changes nothing. It has to move a log file away, and if the stream is
on that file, later commits would go to the moved file and be missing at the next open. LiteDB cannot tell for every
stream. Only if the stream is on that file, open the database without a `LogStream`: LiteDB then uses the file itself.
Otherwise move the file away and keep the stream, which can hold commits that a rebuild without it would miss. An open
with `Upgrade` or `AutoRebuild` that has to rebuild the file is refused in the same way.

A `LogStream` that cannot be written makes the database read-only: `Rebuild` then throws `IOException`. If the stream has
commits, open the database with a writable copy of the stream and call `Checkpoint()`; then rebuild without a `LogStream`.
An open with `AutoRebuild` or `Upgrade` that has to rebuild the file then throws `IOException` too. Without commits in
the stream it rebuilds the file.

The rebuild empties the stream once the new file is in place. If the process ends just before that, the next open with
this stream is refused (103, or 217 and 216 after a password change). The data file then has every commit, and
`data-log-backup.db` has those of the stream: open the database with an empty stream.

## Databases without a file

A database in a caller's stream, `:memory:` or `:temp:` is not rebuilt: `Rebuild()` returns 0 and changes nothing.
Options that ask for another password or collation throw `NotSupportedException`, and so does every
`CompactStorage` value: it asks to write all documents again. To make such a change, create a new database with the
settings you want and copy the documents.

## The connection after a failed rebuild

A rebuild closes the engine before it reads the files. When it fails, the caller gets the rebuild's
own exception, and the same `LiteDatabase` or `LiteEngine` goes on:

- The original is live (also when building the replacement failed, for example on a full disk): it is
  opened again with the password and collation it had.
- The replacement is live: it is opened with the requested password and collation. One exception: when one-file
  Shared also could not delete the marker (the connection then stays closed), the next one-file open restores the
  original, with its old password and collation. Right after the last connection closed that open can still throw
  error 139: retry for a moment. The other exception: a caller's `LogStream` that could not be emptied, or was kept after
  a failed sync in the undo, keeps the connection closed. The data file has every commit that could be read, and
  `data-log-backup.db` keeps the log: open the database with an empty stream.
- Anything else: the engine stays closed. The recovery marker is still there, the file at the path is missing,
  empty or not the one this process holds its locks on, in Direct mode the device failed to sync the data file or the
  log when the engine closed (unless the replacement is live, which has syncs of its own), or the open fails for another reason. `Data["LiteDB.Rebuild.ReopenError"]` of the exception (an
  `AggregateException`) has the reason, and every later call throws an error that names both failures. It says "The
  database was rebuilt" when the replacement is live: the requested password and collation apply then. Dispose
  the connections of this process; with a marker, follow the next section.

Without native admission (`Admission=unsafe-shared-storage`, or a platform without native lock support) the
process holds no lock on the file, so only a missing or empty file is noticed: a rebuild goes on with whatever
database was put at the path.

A rebuild can also succeed and then fail to open its result. The exception is then the one of that open, with
`Data["LiteDB.Rebuild.LiveState"]` set to `replacement-published` and no `ReopenError`; the requested password
and collation apply from then on. In Direct mode every later call says that the database was rebuilt but could
not be opened.

With a log stream of the caller (`EngineSettings.LogStream`), the stream is emptied as soon as the replacement is
live, also when the rebuild failed and had to leave it there. If that fails, the engine stays closed and every call
says so: the data file has every commit, so open it with an empty stream.

If the engine closes with a failed checkpoint, for example because the disk is full, the log still has every
commit. The rebuild goes on, and after its failure the database is opened with that log, as after any reopen.
One-file Shared refuses the rebuild after a failed checkpoint or sync instead, and so does a database with a
caller's `LogStream`, with an `AggregateException` that has the cause. No file has moved, and the connection goes on,
unless a sync failed in Direct mode (see above).

A rebuild that is refused before the engine closes changes nothing: an open transaction, conflicting options,
a second connection, or a Direct connection whose file was moved, deleted or replaced. In Shared mode too the
open transaction goes on. An engine that a storage
failure stopped is not opened by a rebuild. A Dispose that runs beside a failing rebuild waits for it and stays
final. A callback inside the rebuild, for example of your own log stream, may dispose the connection, but must not
wait for a Dispose on another thread: that one waits for the rebuild. A Shared connection opens the live file at its
next call, as it does after every operation; while a recovery marker is there, that call fails with 139.

## What starts automatic rebuild

A file of the 5.x releases has no page checksums, so damage in it shows only when
a structure is read. Every reader of stored bytes reports it as
`LiteException.INVALID_DATAFILE_STATE` (999). That error, and no other, sets the
mark in the file header (byte 191) when the engine closes; the next open with
`AutoRebuild` replaces the file by its readable contents and keeps the original as
`-backup`. A read-only open changes nothing at all, unless it asks for
`AutoRebuild` and the file has the mark already. While other connections or processes
use a one-file Shared database, a marked file is opened as it is; the next open that
has the file alone rebuilds it. A writable open that finds the
damage while it reads changes only the mark. The first writable open of a 5.x file
also rebuilds its indexes: damage that shows only then (a free list, a page
counter) can leave the file in the new format, with every document and the mark.

5.0.6 to 5.0.11 could cut the list that leads from a document with a multikey index
to its index nodes. As long as only these lists are short, no document or key is
lost: the first writable open builds the lists and indexes of such a collection
again. After many updates the same releases can also have damaged the links of the
indexes. That is reported as damage, and `AutoRebuild` restores the documents.

A `Shared` connection reads on a read-only snapshot, which cannot mark the file. It
repeats the failed read when it next opens the file for writing or is disposed, and
sets the mark then. Dispose waits at most two seconds for other connections, and
otherwise leaves the mark to the next connection that reads the damage. A connection
does not repeat a query on `$query` or `$file`, which can write. A reader that is
still open after its connection was disposed reports damage, but does not mark the
file.

I/O errors and wrong arguments keep their own type and never set the mark. Damage
in another database, from which the caller reads the documents or ids for
`Insert`, `Update`, `Upsert` or `Delete`, only rolls back the operation in this
one.

A header whose collation, page identity or collection list is damaged cannot be
opened, so it cannot be marked either. With `AutoRebuild` it is rebuilt in the same
open (in the next one if the damaged header is still in the log), if the settings
and the file rights allow it. The collation is stored only there: if it is the
damaged part, pass the original one as `Collation`, otherwise the open is refused.
A timeout, checkpoint size or size limit that cannot be used is no damage: it is
read as the nearest valid value. A rebuild raises a size limit that is below the
size of the new file.

The rebuild reads the data pages and then the primary key, which finds documents
on pages that no longer say what they are. Each document, index or page
that cannot be read has an entry in the collection `_rebuild_errors`. A collection
whose name is lost is kept as `col_<page number>`, or under a short name when so
many names are lost that these do not fit into the header, followed by `_` if that
name is taken; so is one that shares its name or its page with another collection,
because nothing tells which entry is right. A document is lost and reported when a
page of its content names another existing collection. Two documents that lead to
the same content are both kept and both reported: one of them has the wrong
content. A document whose damaged `_id` equals that of another one never replaces
it. When a page in the log is in the place of another one, the documents of that one
come from the version before: they can lack their last changes, and each has an
entry. An index whose expression fails on a damaged value is reported and left out,
and so is a unique index when two recovered documents have the same key; the
documents stay, so create it again after the value is corrected. Until then a
unique index that was left out does not refuse duplicates. `Rebuild()` fails on
duplicate keys instead and changes nothing.
When the header has no space for the name `_rebuild_errors`, the documents are kept
without the reports: a trace warning says how many there are, and the original file
stays as the backup.

A failure that says nothing about the stored bytes (an I/O error, missing rights,
too little memory) stops the rebuild and leaves the original file. A damaged value
that is still a valid value, also in the expression of an index, cannot be
recognized.

## Recovering a guarded database

1. Stop users of the database. Preserve copies of the marker and every live,
   backup, WAL and replacement file before changing anything. Use the exact paths
   recorded in the marker; suffixes can differ after multiple rebuilds.
2. Recover to a separate filename. Either copy the original data **and its matching
   original WAL**, or use the completed replacement with the password and collation
   requested by rebuild. The original data can still be at the live path if its
   retraction failed. Never combine replacement data with the original WAL.
   If the database had a `LogStream`, the backup WAL is a copy of it: put it at the log name and open the
   database **without** a `LogStream`, which would hide the file and its commits. Call `Checkpoint()` before you
   use a stream again.
3. Open and verify the recovered copy, including acknowledged WAL-only commits.
   Checkpoint and close it before publishing it at the canonical path. Preserve the
   original evidence until recovery has been verified.
4. Restore the verified complete database, ensuring no incompatible WAL remains
   at the live WAL path. Remove the recovery marker **last**, then reconnect with
   the settings matching the recovered database.

The marker is a conservative access guard, not an automatic recovery journal.
Interrupted installations require verification; removing the marker alone does
not repair a missing data/WAL pair. Caller-provided streams and older LiteDB
versions do not consult this filename-based guard, so do not use them to bypass it.

Regression coverage includes the repeated-failure cases from #2979, an exhaustive
installation/rollback matrix, marker creation and cleanup failures, reads and
writes through reused shared connections, fresh opens, encryption and collation
changes, and original-pair/replacement recoverability.

### Mapped Shared maintenance

One-file Shared (`SharedOneFile`) maintenance uses the same backup/candidate installation
and bounded rollback, with a checksummed binary recovery guard containing exact
file identities. It first flushes a pending record and durably publishes the
guard, then syncs installation renames. Before marker removal, an offline mapped
opener holding bootstrap, exclusive DMS, main and WRITE can repeatedly restore
the identified original data/WAL pair. It removes the guard only after that pair
is established. A pending record alone means no installation rename was admitted.
Unknown/damaged/partial records still refuse; Direct and legacy Shared never
automatically interpret this extension. Preserve guarded files for inspection.
See [mapped ownership](shared-one-file-ownership.md#phase-3-c-maintenance-and-final-close)
for rekey and final-close ordering and the tested fault-model limits.

Mapped guard recovery requires a writable open. `ReadOnly` or internal
`ReadOnlyStorage` refuses with error 139 before recovery creates coordination
files or changes any bundle bytes, even with `Upgrade=true`. Relative paths,
`./` spellings and parent-directory symlinks resolve to the canonical guard
namespace before lookup and bootstrap. Moving a guarded bundle elsewhere does
not authorize rewriting its recorded absolute paths: move it back or preserve it
for offline inspection. Foreign identities, hardlinks and malformed/checksum-invalid
records are refused before the first recovery mutation; record reads are bounded
to 64 KiB before allocating their buffer.

Explicit `Upgrade=true` retains the Direct v7 contract: after protected header
inspection, mapped mode opens a writable maintenance core under main/WRITE and
sole-participant DMS, completes the rebuild, and then applies the requested
read-only facade. A modern file with a no-op upgrade retains read-only storage
semantics. Upgrade does not bypass an existing incomplete-rebuild guard.

`SharedOneFileRebuildPowerLoss_Tests` extends the existing
`PromotionPowerLossStream` byte model with `RebuildDirectoryCrashDevice`.
It enumerates all pre/post-barrier namespace images from the real forward,
bounded-rollback and recovery code, then explores interrupted recovery to a
fixed point. Every reachable image must recover without refusal and preserve
complete committed documents, indexed results and an unrelated indexed
collection through two cold opens. It includes absent original WALs, plaintext
and encrypted files, every lost/torn pending-write prefix, every damaged guard
prefix, and independently reordered candidate/guard cleanup deletions. The
committed-state oracle is checked against a deliberately stranded WAL.

This is a finite modeled-power-loss test of the guard protocol, assuming atomic
same-directory rename and successful file/directory sync. Published guards cannot
tear under those assumptions; torn published guards are separately tested as
corrupt input and must preserve the bundle. Inode identities are opaque tokens
remapped consistently when materializing copies. It is not a device-reset test,
a model of the entire storage stack, or filesystem/ARM qualification.
