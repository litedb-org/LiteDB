## Files of LiteDB 5.0.0 to 5.0.5 open again

6.0 prereleases refused every file that LiteDB 5.0.0 to 5.0.5 created with "Database index
ordering/collation differs from this comparer or runtime", also if a later 5.x version had used the file
since. They now open and are upgraded like other 5.x files. The refusal never changed a file.

- A `LIMIT_SIZE` that was set with 5.0.0 to 5.0.5 is not taken over. 5.0.6 and later ignored it too. Set it
  again if you need it.
- LiteDB 5.0.0 to 5.0.11 could leave dead entries in the indexes when documents with an array index such as
  `$.tags[*]` were updated or deleted. Queries on such a collection can then fail or return wrong documents,
  in 5.0.21 as in 6.0. Run `Rebuild()` once to repair the indexes; the documents are not affected.
