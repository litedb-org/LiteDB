## Files of LiteDB 5.0.0 to 5.0.5 open again

6.0 prereleases refused every file that LiteDB 5.0.0 to 5.0.5 created with "Database index
ordering/collation differs from this comparer or runtime", also if a later 5.x version had used the file
since. They now open and are upgraded like other 5.x files.

- A `LIMIT_SIZE` that was set with 5.0.0 to 5.0.5 is not taken over. 5.0.6 and later ignored it too. Set it
  again if you need it.
- LiteDB 5.0.0 to 5.0.3 wrote broken indexes when they ran on a newer .NET such as .NET 8: documents were
  found by `_id`, but not in `FindAll` or other scans. Such a file is refused with "has entries behind its
  end". Open it with `auto-rebuild=true`, a second time if the first open fails. That rebuilds it with all
  documents and keeps the original as a backup. If such a version stored an `_id` twice, the rebuild keeps one
  of the two and lists the other in `_rebuild_errors`; duplicates in a unique index can make it fail.
- LiteDB 5.0.0 to 5.0.11 could damage indexes of collections with an array index such as `$.tags[*]` when
  documents were written. Queries then failed or returned wrong documents, in 5.0.21 too. The first writable
  open repairs these indexes. If it reports damage instead, open the file with `auto-rebuild=true`.
