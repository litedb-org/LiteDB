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

If recovery itself fails, the marker remains. Direct and shared file-backed opens
throw `LiteException.REBUILD_INCOMPLETE` (139), including read-only opens and opens
requesting upgrade or automatic rebuild. Checking happens before opening or
creating database files: a missing canonical file cannot become an empty database,
and original data missing its required WAL cannot silently serve stale rows.
An empty or partially written marker also blocks access. Marker access errors
propagate rather than being treated as evidence that recovery completed.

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
and sync clients briefly open a newly written file on Windows.

## What starts automatic rebuild

A file of the 5.x releases has no page checksums, so damage in it shows only when
a structure is read. Every reader of stored bytes reports it as
`LiteException.INVALID_DATAFILE_STATE` (999). That error, and no other, sets the
mark in the file header (byte 191) when the engine closes; the next open with
`AutoRebuild` replaces the file by its readable contents and keeps the original as
`-backup`. A read-only open changes nothing at all, unless it asks for
`AutoRebuild` and the file has the mark already. A writable open that finds the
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
