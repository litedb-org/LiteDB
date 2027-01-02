## Files read in a transaction

When another thread replaced a file after a transaction had read its record, for example with `FindById`, and before
it read the content, the transaction got the new content with the old name, length and metadata. It now reads
the content that belongs to the record it sees, as long as the transaction runs. This also holds for a file that was
deleted meanwhile.

One limit: changes that the transaction itself made directly in the `_chunks` collection, not through `FileStorage`, can
be missing from such a read until it commits.
