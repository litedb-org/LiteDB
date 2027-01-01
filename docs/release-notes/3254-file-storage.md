## FileStorage replaces a file as a whole

`OpenWrite` keeps the content and metadata of an existing file until the stream is flushed
or disposed, and then replaces both together. If the new metadata is refused, the process
ends or a write fails, the old file stays. After a failed write the stream stores nothing
any more: open a new one. As for every write, an error of the automatic checkpoint right after
the commit, for example on a full disk, is reported although the new
content is stored, and the database has to be reopened. A `Write` with invalid arguments is
not a failed write: it changes nothing, and `Dispose` still stores what was written before it.

The last writer that opens a file wins. If another writer has opened or replaced the file
since, or it was deleted, or a rollback removed the new content, the next `Write` that stores
a chunk, `Flush` or `Dispose` throws instead of storing it. A `Write` that only fills the
buffer does not notice, and after an error `Dispose` does nothing. When the stream was flushed
before and nothing was written since, a later change of another writer or a rollback simply
stays. A `SetMetadata` call while a stream is open is overwritten by its next flush, as before.

For an existing file, the new content is written next to the old one and copied into place
at the end. While that runs, the data file and the log together can grow by about four times
the size of the new content and once that of the old one. About twice the size of the new
content can stay in the data file for later writes until a rebuild, so a `LIMIT_SIZE` must
allow the old content plus about twice the new one.

The copy also locks the files and chunks collections, so other file writes wait for it. A
writer that waits longer than the `TIMEOUT` for these locks fails and has to start again. For
large files prefer `Upload` outside a transaction, which replaces a file without the second
copy. A new file is written once, as before.

Disposing the stream stores what was written so far, also when the code between failed. Use
`Upload` for a source that can fail: it stores all of it or nothing. The source stream must not
call `Commit` or `Rollback` on the same database: a commit there would store half of the file,
and a failed upload rolls back a transaction that the source began. While a stream is open,
the chunks collection has a small document that marks its writer, also for an empty file. It,
and content that an interrupted writer left, are removed by the next write of the file or the
deletion of a stored one, but not by an older version of LiteDB. An id of nearly 1023 bytes,
the limit of a key, could store an empty file with `OpenWrite` before and is now refused.

`FileInfo` of an open writer shows the length and chunks of the stored content until the next
flush. Before, it counted the chunks that were written.

Inside a transaction of the caller, a replacement that the database refuses rolls that
transaction back, as every other refused write does. Metadata that `OpenWrite` or `Upload`
refuses before the first write, because it is too large or nested too deeply, leaves the
transaction open: roll it back if its earlier writes must not stay. A `Commit` that the mapper or the
read transform calls while a file is stored is refused, and a `Rollback` there makes the
replacement fail. If that code stores, opens or deletes the same file before the new content
is written, a stream with content that is not stored yet fails as well. `SetMetadata` fails when
the mapper stores the same file meanwhile.

A file with the id `0`, an empty `Guid` or an empty `ObjectId` is stored under that id.
Before, its record got a generated one and the file could not be found again. To repair such
a file, store it again and delete the record with the generated id from the files collection.
